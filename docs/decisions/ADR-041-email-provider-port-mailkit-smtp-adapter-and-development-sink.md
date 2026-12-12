# ADR-041: Email Provider Port, the MailKit SMTP Adapter and the Development Sink

- **Status:** Accepted (2026-12-11, by the project owner, with the Phase 10 plan)
- **Date:** 2026-12-11
- **Phase:** 10 (Notification)
- **Related:**
  - [ADR-018](ADR-018-account-security-tokens-and-security-email-delivery.md): section 4 (the development mail sink) is amended by [ADR-042](ADR-042-security-email-intake-and-encrypted-transient-content.md)
  - [ADR-040](ADR-040-notification-service-design.md): the delivery loop that calls this port
  - [ADR-008](ADR-008-docker-compose-first.md): Compose holds infrastructure, and the `mailsink` profile runs Mailpit
- **Rule applied:** CLAUDE.md, "no technology changes (a new library category) without an architecture review and an ADR". This ADR is that review for the one new package family, MailKit and MimeKit.
- **Design and evidence:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md).

## Context

- **No email or templating package exists in the repository.** Identity's development mail sink is its own Debug-only project (ADR-018 section 4).
- **Notification needs one production adapter** and a way to run locally without a real provider.
- **The adapter must classify errors.** The delivery loop (ADR-040 sections 4 to 6) needs to tell a transient failure from a permanent rejection, a configuration error and an ambiguous outcome.
- **A development sink must not be reachable in production.** ADR-018 section 4 solved this for Identity with five layers. Notification needs the same assurance with fewer moving parts, because it has one adapter and not two projects.

## Decision

### 1. The port

`IEmailSender` in `Notification.Application`. It takes a prepared message (recipient, subject, text body, HTML body, `Message-ID`, headers) and returns exactly one of:

| Result | Meaning |
|---|---|
| `Accepted` | The provider accepted the message. Carries the provider's message identifier when it gives one. |
| `Transient` | Try again later. |
| `Permanent` | The provider rejected this message. Do not retry. |
| `ConfigurationError` | The adapter's own setup is wrong (credentials, sender, TLS). The notification goes to `RequiresIntervention`. |
| `Ambiguous` | The message may or may not have been accepted. |

The port carries no SMTP type. The Application and Domain layers never reference MailKit.

### 2. The adapter: MailKit and MimeKit

`SmtpEmailSender` in `Notification.Infrastructure`, the only place that references the packages.

- **New packages:** `MailKit` and `MimeKit`, versions in `Directory.Packages.props` only, each with a licence comment.
- **Licence:** MIT. It is compatible with the repository's use and needs no notice beyond the package metadata.
- **Maintenance:** MailKit is the library the .NET team's own documentation recommends for SMTP, and it is actively maintained (re-checked when the package is added in M4, with the version and the date recorded in `Directory.Packages.props`).
- **What it sends:** a `multipart/alternative` message with a text part and an HTML part, a deterministic `Message-ID` (section 5), a `From` from configuration, and UTF-8 throughout.

### 3. Why not `System.Net.Mail.SmtpClient`

- Its own documentation marks it as not recommended for new development.
- It cannot report where in the SMTP conversation a failure happened. The ambiguous-outcome policy (ADR-040 section 6) needs to know whether the failure came before or after `DATA`.
- It has weak support for modern TLS modes, cancellation and per-command timeouts.
- It cannot give the SMTP reply codes and enhanced status codes that the classification below uses.

### 4. Error classification

| Condition | Result |
|---|---|
| A connect failure, a name resolution failure or a timeout **before** `DATA` | `Transient` |
| An SMTP `4xx` reply | `Transient` |
| An SMTP `5xx` reply about the recipient or the mailbox (for example `550`, `551`, `553`, `554`) | `Permanent` |
| `535` (authentication), `5.7.x` sender or relay errors, a TLS negotiation or certificate failure | `ConfigurationError` |
| A timeout or a dropped connection **after** `DATA` was sent | `Ambiguous` |
| Cancellation by the caller (shutdown) | Not a result. The attempt stays `InFlight` and is treated as ambiguous by the next lease holder. |

- **A `421` during the conversation** is `Transient`. A `421` after `DATA` is `Ambiguous`.
- **An unknown reply code** is `Transient` for `4xx`, `Permanent` for other `5xx`, and a message that cannot be classified is `Transient` with the code `unclassified`. It is never `Accepted`.
- The adapter never puts the recipient, the subject or the body into an exception message or a log. Only the reply code and the enhanced status code are logged.

### 5. `Message-ID`

`<{notificationId}@{senderDomain}>`, where the domain is that of `FromAddress`. It is **deterministic**: a retry after an ambiguous outcome sends the same ID, so a receiving system that deduplicates by `Message-ID` sees one message. It is not a delivery guarantee (ADR-040 section 6).

### 6. Configuration (`Notification:Email`)

| Setting | Meaning |
|---|---|
| `Provider` | `Smtp` or `DevelopmentSink`. **No default.** |
| `Host`, `Port` | The SMTP server. The port has no default, because it depends on `Security`. |
| `Security` | `StartTls` or `SslOnConnect`. `None` is valid for the development sink only. |
| `Username` | The SMTP account |
| `Secret` | The account's secret. **From the environment or secrets only**, never committed. It is not named `Password`, because `ServiceOwnershipTests` bans credential-like member names in every service but Identity. |
| `FromAddress`, `FromName` | The sender. The `Message-ID` domain is the domain of `FromAddress`, which is also the EHLO name. |
| `Timeout` | The bound of one whole send (connect, authenticate, send) and the timeout of every command. Default 30 seconds, 1 second to 5 minutes. The delivery lease must be at least twice this value (ADR-040 section 4). |

- **Fail fast.** Options are validated at startup. A missing value, an unknown `Provider`, a port out of range or a bad `FromAddress` refuses to start the service.
- **Outside Development:** `Provider` must be `Smtp`, `Security` must be a TLS mode, and `Username` and `Secret` must be present. Otherwise startup fails. `Smtp` requires a TLS mode in every environment.
- **In Development with no `Provider`**, the host starts with a sender that refuses every message (`email-provider-not-configured`, a configuration error): the notification goes to `RequiresIntervention` and `/health/delivery` shows it. This is a valid configuration, so readiness stays healthy.
- `/health/ready` reports the configuration's validity, never the server's reachability: an unreachable provider delays delivery and must not take the API out of rotation.
- **Where the adapter learns that the message content was sent.** MailKit does not say which command a socket failure interrupted. The adapter watches the server's replies through MailKit's protocol logger hook and records the `354` that answers `DATA` (or a client `BDAT` command, as defence in depth). The adapter also clears CHUNKING and BINARYMIME from `SmtpClient.Capabilities` before sending, so MailKit always uses `DATA`: with `BDAT` there is no `354`. A timeout, a disconnect or an I/O failure after it is `Ambiguous`; before it, `Transient`. A command rejection (`SmtpCommandException`) is a definite answer and is classified by its reply code, except a `421` after the `354`.

### 7. The development sink

`Provider = DevelopmentSink` is **the same adapter** with no TLS and no authentication, pointed at a local mail catcher (the Compose `mailsink` profile, Mailpit, SMTP on 1025, web on 8025).

- **Refused outside Development:** startup fails if the environment is not `Development`.
- **Host restriction:** the host must be a loopback address, `localhost`, or `mailpit` (the Compose host name). Any other host refuses to start. The sink also refuses a TLS mode, a username and a secret.
- **Never committed enabled:** no committed configuration file sets `Provider` to `DevelopmentSink`. The value comes from the environment.
- **Tests:** two architecture tests (no committed configuration enables the sink; the committed non-Development configuration has no `DevelopmentSink`) and a test of the startup refusal (outside Development, with a non-local host).
- **CI:** the release publish check that today looks for `*DevMailSink*` in Identity's output is replaced, when Identity's sink is retired (ADR-042 section 7), by a check that no committed configuration enables the sink. Because the sink is a configuration value of the production adapter and not a separate assembly, no assembly-presence check applies to Notification.

### 8. Why one adapter and a flag, not a separate sink project

ADR-018's five layers exist because Identity's sink is a **different implementation** that must never ship. Notification's sink is the **production code path** with TLS and authentication switched off, so a separate assembly would mean the sink and the production sender could differ. Testing the real adapter against the real sink is the point. The risk that remains (the flag in production) is covered by sections 6 and 7.

## Consequences

- **Positive:**
  - One adapter is tested against a scripted SMTP server and against Mailpit.
  - The classification table is the single place that decides retry, failure and intervention.
  - Switching providers needs configuration only, as long as the provider speaks SMTP.
- **Negative:**
  - A third-party package family is added to the supply chain, and its updates are reviewed.
  - SMTP acceptance is the only outcome the adapter can report, so there is no delivery, bounce or complaint information (a production gate).
  - The sink flag is configuration, so its protection is startup validation and tests, not the absence of code.

## Alternatives considered

- **`System.Net.Mail.SmtpClient`:** see section 3. Rejected.
- **A provider's HTTP API (an email service SDK):** it ties the service to one vendor and adds a library per vendor. The port allows it later. Rejected for Phase 10.
- **A separate Debug-only sink project like Identity's:** see section 8. Rejected.
- **No development sink:** developers would need real credentials or no email path. Rejected.
- **Retrying inside the adapter:** the delivery loop owns retries, leases and the attempt record. Hidden retries would multiply ambiguity. Rejected.
