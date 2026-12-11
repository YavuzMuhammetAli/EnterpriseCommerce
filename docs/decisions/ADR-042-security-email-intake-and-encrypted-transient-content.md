# ADR-042: Security-Email Intake and Encrypted Transient Content

- **Status:** Accepted (2026-12-11, by the project owner, with the Phase 10 plan)
- **Date:** 2026-12-11
- **Phase:** 10 (Notification)
- **Related:**
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): `svc-` service clients, `private_key_jwt`, local validation
  - [ADR-018](ADR-018-account-security-tokens-and-security-email-delivery.md): the handover design (section 3, "E2") and the development mail sink (section 4)
  - [ADR-040](ADR-040-notification-service-design.md): the notification lifecycle and delivery
  - [ADR-041](ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md): the email provider
- **Implements:** [IDENTITY_API_CONTRACT.md section 4a](../api/IDENTITY_API_CONTRACT.md#4a-outbound-security-email-handover-to-notification-internal), the endpoint Identity already calls.
- **Resolves:** [PHASE_2_2_AUTHENTICATION_FLOWS.md section 5.6.4](../architecture/PHASE_2_2_AUTHENTICATION_FLOWS.md#564-delivery-of-security-emails), "stores the body encrypted and deletes it on completion ... This is decided in the Notification design". **Corrects** the wording of [SERVICE_CATALOG.md section 9](../architecture/SERVICE_CATALOG.md#9-notification) ("never persists the link or the rendered body"): see section 5.
- **Amends:** ADR-018 section 4, the development mail sink: it is **retired from Identity** and Notification's sink replaces it (section 7). ADR-018's status line points here. Its decision text is not rewritten.
- **Does not change:** E3 (the opaque-reference handoff) stays deferred, so [PROJECT_DECISIONS.md section 13](../architecture/PROJECT_DECISIONS.md#13-explicitly-deferred-decisions) keeps its E3 row.
- **Contract:** [NOTIFICATION_API_CONTRACT.md](../api/NOTIFICATION_API_CONTRACT.md) section 6.

## Context

- **Identity already hands over.** `NotificationSecurityEmailDispatcher` calls `POST /internal/v1/security-emails` with `deliveryId`, `purpose` (`EmailConfirmation` or `PasswordReset`), `recipient` and `link`, an `Idempotency-Key` equal to the delivery ID, and a service token (client `svc-identity`, scope `svc.notification.security-email`). Nobody serves it, so Identity cannot run outside Development.
- **Identity's reading of the answer:** `2xx` and `409` mean accepted. `401`, `408`, `429` and `5xx` are retried. Other `4xx` are permanent. Identity mints the token after the claim and retries up to three times **with the same link**. Its `Sent` status means "accepted by Notification".
- **The link is a credential.** It contains a single-use token (ADR-018 section 1). Identity stores only the token's hash, so the link cannot be recreated if Notification loses it.
- **The delivery is asynchronous at Notification.** After it answers `202`, a worker sends the email, possibly after retries. The link and the address must survive until then, which can be minutes. The text "never persists" cannot hold for that window without losing mail on every restart.
- **No locale is stored anywhere,** and no endpoint returns an address by subject.

## Decision

### 1. The endpoint

`POST /internal/v1/security-emails`

- **Caller and authorization:**
  - a service token (`ec_ptype=service`), audience `notification-api`, scope `svc.notification.security-email`
  - a client in `Notification:SecurityEmails:AllowedClientIds`, **empty by default**, accepting only `svc-` client IDs. Deployment configuration adds `svc-identity`.
  - a user token, another audience or scope, or a client outside the allow-list is refused (`401`, `403`)
- **`Idempotency-Key`** is required and **must equal `deliveryId`.** A missing key, a malformed one, or a key that differs from `deliveryId` answers `400 validation-failed`.
- **The Gateway never routes it.** `/internal/**` stays blocked globally.

### 2. Validation

| Member | Rule |
|---|---|
| Body | At most **8 KiB** (`413` above it). JSON, no unknown member. |
| `deliveryId` | A GUID |
| `purpose` | `EmailConfirmation` or `PasswordReset`. Any other value is `400`. |
| `recipient` | A valid email address, at most 254 characters |
| `link` | An **absolute `https` URL.** Its origin must be in `Notification:SecurityEmails:AllowedLinkOrigins`, and its path must be the path of the purpose's landing page. The list is required outside Development. |
| `expiresAtUtc` | Optional, a timestamp in the future (section 6) |

- **Why the link origin is checked:** Notification renders the link into an email that a user will click. An allow-listed origin and path stop a misconfigured or compromised caller from turning Notification into a phishing relay.
- A violation answers `400 validation-failed` with `errors` naming the member (never echoing the value). Identity treats it as permanent.

### 3. Behaviour and answers

One transaction inserts the `Notification` row and its `ProtectedContent` (section 4), with the idempotency key `security:{clientId}:{deliveryId}` and a **request fingerprint**, then answers.

| Case | Answer |
|---|---|
| New key | `202` with `{ "notificationId": "...", "status": "Pending" }` |
| Repeated key, same fingerprint | `200` with the same body (`status` is the current one) |
| Repeated key, different fingerprint | `422 idempotency-key-reuse` |

- **The fingerprint** is the SHA-256 of the canonical purpose, normalized recipient, link and `expiresAtUtc`. The link carries a 256-bit token, so the hash cannot be inverted to the address in practice, and storing it does not store the address.
- **Why a mismatch is `422` and never `409`:** Identity reads `409` as accepted. Answering `409` for a different body would make Identity mark a different email as `Sent`. `422` is a permanent rejection for Identity, which is the truth. This also follows the API contract's rule: the same key with a different payload returns `422`.
- **A repeat after a terminal state** (`Sent`, `Failed`, `Suppressed`) still answers `200`: the content is gone, the row and the fingerprint remain.
- **Nothing is logged** of the recipient, the link or the body. Request logging records the path only, and the host redacts the query string.
- **A database failure** answers `503` with `Retry-After`. Identity retries, and the key makes the retry safe.

### 4. Encrypted transient content

The recipient and the link are the only personal and credential data Notification holds, and only for security emails.

- **Where:** the table `ProtectedContents`, separate from `Notifications`. Primary key and foreign key `NotificationId`, `Ciphertext` (bounded `varbinary`) and `ExpiresAt`. The `Notifications` row never holds either value.
- **How:** ASP.NET Core Data Protection, purpose string `Notification.SecurityEmailContent.v1`. The plaintext is a small JSON document of the recipient and the link. The key ring is persisted, following Identity's `DataProtectionSetup` pattern: the file system with a certificate outside Development.
- **When it is read:** at each delivery attempt, in memory, to build the message. It is never copied back to any other table, log or metric.
- **When it is deleted:**
  - **In the same transaction as the transition to a terminal state** (`Sent`, `Failed`, `Suppressed`).
  - **At `ExpiresAt`**, by a sweep, whatever the notification's state. `ExpiresAt` is the notification's maximum age (ADR-040 section 5).
  - A notification in `RequiresIntervention` keeps its content until `ExpiresAt` and is then not requeueable.
- **Lost or unreadable content:** if the row is gone or decryption fails (for example the keys were lost), the notification becomes `Failed` with the code `content-unavailable`. The user requests a new email, which mints a new token and supersedes the old one (ADR-018 section 3).
- **A shared key store** is a production gate: instances must share the key ring, and the rotation of its certificate is decided with the Data Protection key store of PROJECT_DECISIONS section 13.

### 5. What this changes in earlier wording

- **PHASE_2_2 section 5.6.4** offered two options: store no body, or "store the body encrypted and deletes it on completion, within the token lifetime", decided in the Notification design. This ADR chooses the second, and stores the **recipient and the link**, not a rendered body. The email is rendered at each attempt, from the template and the decrypted content.
- **SERVICE_CATALOG section 9** says Notification "never persists the link or the rendered body of a security email". After this ADR the accurate statement is: **Notification never persists a rendered body, and persists the link and the recipient only as encrypted, transient content that is deleted at the terminal state or at expiry.** SERVICE_CATALOG is corrected when the implementation lands (Phase 10 M10).
- **IDENTITY_API_CONTRACT section 4a** says Notification must "never log, persist or forward the link or the rendered body ... beyond delivery". "Beyond delivery" is read as: not after the delivery's terminal state or expiry. The encrypted window of section 4 is within delivery.

### 6. The optional `expiresAtUtc`

Section 4a gains one **optional** member, `expiresAtUtc`: the token's expiry. It is an addition, not a break.

- Identity's processor sends it (`SecurityEmailMessage` gains `ExpiresAt`).
- When present, the notification's maximum age is `min(expiresAtUtc, the purpose's cap)`, so Notification never sends an email whose link has expired.
- When absent, Notification's own purpose caps apply (ADR-040 section 5).
- A value in the past is `400 validation-failed`.
- IDENTITY_API_CONTRACT section 4a is updated with the Identity change in Phase 10 M6.

### 7. Rollout, rollback and the retirement of Identity's development sink

**Rollout order, outside Development: Notification first, then Identity.** Identity refuses to start without `Identity:Notification:*` (ADR-018 section 3). The allow-list entry for `svc-identity` is a deployment setting.

**Rollback:** if Notification is down or removed, Identity's handover fails as transient. No `Sent` status is recorded, the user sees the same neutral response, and the user requests a new email later. No credential is lost, because none is stored outside Notification's encrypted window.

**Retirement of the development sink, in its own commit, after the Identity-to-Notification end-to-end tests pass.** Conditions:

- the new end-to-end project `EnterpriseCommerce.SecurityEmail.EndToEndTests` passes: registration to the confirmation email to the link consumed; password reset; a duplicate handover leads to one notification; Notification down leaves Identity without `Sent`; retry and recovery; the development sink refused outside Development; exactly one dispatcher
- **The retirement removes:** the `EnterpriseCommerce.Identity.DevMailSink` project, its Debug-only reference, the `#if DEBUG` registration, the `Identity:DevelopmentMailSink` guard settings and their `DevelopmentAdapterTests` entries, and the CI step that checks the publish output for `*DevMailSink*` (replaced as ADR-041 section 7 says).
- **It keeps** the Compose `mailsink` profile (Mailpit). It now serves Notification.
- ADR-018's status line and CLAUDE.md are updated at the same time.

**Why Identity and Notification can never both deliver one accepted request.**

- After a `2xx` or `409`, Identity records `Sent` and never sends that delivery again. Reconciliation never resends and never mints a token (ADR-018 section 3).
- Identity registers **exactly one** dispatcher. Today the development sink replaces the Notification dispatcher, and it never adds a second path. After the retirement only the Notification dispatcher exists. A test asserts it.
- Notification never calls Identity to resend, and a security email has no other source. A second delivery of the same `deliveryId` is deduplicated by the key (section 3).

## Consequences

- **Positive:**
  - Identity can run outside Development, and the contract it already uses is implemented unchanged (one optional member added).
  - A restart or a provider outage loses no security email within its lifetime.
  - The credential is encrypted at rest, deleted at the terminal state, and never in a log, a metric, an event or a rendered copy.
- **Negative and accepted:**
  - Notification holds a credential in encrypted form for up to the purpose's lifetime. A stolen database without the key ring yields nothing usable, and one with both within the window yields an unexpired link. This is the cost of asynchronous delivery.
  - Data Protection keys become an operated asset (a production gate).
  - Two earlier documents' wording is corrected.

## Alternatives considered

- **Store nothing and send synchronously inside the request:** the request would wait for SMTP and its retries, Identity's three attempts would resend on timeouts, and a provider outage would fail every handover. Rejected.
- **Hold the content in memory only:** a restart would lose accepted emails after Identity recorded `Sent`, and Identity's reconciliation never resends. Rejected.
- **Store the link and the address in plaintext:** a database leak would expose live credentials. Rejected.
- **Store the rendered body:** the body would hold the same credential plus more, and a template change could not apply to a retry. Rejected.
- **E3 now (an opaque reference over Kafka, Notification fetches the link):** it depends on Identity's messaging work and adds an Identity endpoint and a mint per fetch. It stays deferred (PROJECT_DECISIONS section 13).
- **Answer `409` on a mismatching repeat:** Identity would treat it as accepted. Rejected (section 3).
- **Keep Identity's development sink beside Notification's:** two sinks and two dispatch paths would make "exactly one delivery" untestable. Rejected.
