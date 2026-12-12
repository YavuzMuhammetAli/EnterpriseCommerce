# Notification Operations

How to run, configure, observe and recover the Notification service: the security-email intake, the delivery worker, the three event consumers and the email provider. The customer-facing API is described in the contract.

- **Decisions:** [ADR-040](../decisions/ADR-040-notification-service-design.md) (design, lifecycle, retry and the operator runbook), [ADR-041](../decisions/ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md) (the email port, the SMTP adapter, the development sink), [ADR-042](../decisions/ADR-042-security-email-intake-and-encrypted-transient-content.md) (the intake and the encrypted content), [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md) (recipient resolution) and [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md) (the event subscriptions).
- **Contracts:** [NOTIFICATION_API_CONTRACT.md](../api/NOTIFICATION_API_CONTRACT.md), and the events it consumes: [ORDER_EVENTS.md](../events/ORDER_EVENTS.md), [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md) and [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md).
- **Design:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md).

**What Notification needs, and what it never needs.** It sends an email through one SMTP provider. A customer or merchant email starts from an event (Kafka), and the recipient's address is resolved per attempt from Order, Tenant & Merchant and Identity over HTTP; a security email starts from Identity's handover and carries its own recipient and link, encrypted, for a short time. The provider, Kafka and the three services are **never part of readiness**: an outage delays emails (they are retried within their maximum age) and never takes the API out of rotation. Notification publishes no events and stores no email address except the encrypted security-email content.

## 1. Local start

Notification runs on `https://localhost:7109` (HTTP `5109`). It calls Order, Tenant & Merchant and Identity, reads three Kafka topics, and hands its mail to an SMTP server.

1. Generate the development clients once: `dotnet run deploy/dev/bff-dev-keys.cs`. It registers `svc-identity` (the handover to Notification) and `svc-notification` at Identity, and writes (outside the repository, never committed) `notification-services.ps1/.sh` for Notification, and the matching settings and allow-list entries for Identity (`identity-clients`), Order (`order-services`) and Tenant & Merchant (`tenant-merchant-identity`).
2. Start the infrastructure: `docker compose --profile sqlserver --profile kafka --profile mailsink up -d --wait`. On a broker created before Phase 10, create the new topics once with `docker compose --profile kafka run --rm kafka-init` (`notification.orders.dlt`, `notification.payments.dlt` and `notification.fulfillments.dlt`).
3. Load the generated settings, then set the rest. PowerShell: `. $env:USERPROFILE/.enterprisecommerce/bff-dev/notification-services.ps1`; bash: `source ~/.enterprisecommerce/bff-dev/notification-services.sh`. The script sets `Notification__ServiceClient__TokenEndpoint`, `PrivateKeyPath` and `KeyId`, the three base addresses (`Notification__OrderContexts__BaseAddress`, `Notification__MerchantRecipients__BaseAddress`, `Notification__RecipientAddresses__BaseAddress`) and `Notification__SecurityEmails__AllowedClientIds__0=svc-identity`. Set (environment or user secrets, never committed):
   ```bash
   export ConnectionStrings__NotificationDatabase='Server=(localdb)\MSSQLLocalDB;Database=EnterpriseCommerce_Notification;Integrated Security=true;TrustServerCertificate=true'
   export Notification__Database__ApplyMigrationsAtStartup=true        # Development only
   export Notification__Kafka__BootstrapServers=127.0.0.1:9094         # the three consumers
   export Notification__Email__Provider=DevelopmentSink Notification__Email__Host=localhost Notification__Email__Port=1025
   export Notification__Email__Security=None Notification__Email__FromAddress=notifications@example.test
   dotnet run --project src/Services/Notification/EnterpriseCommerce.Notification.Api --launch-profile https
   ```
   Read the mail at `http://localhost:8025` (the `mailsink` profile, Mailpit). `appsettings.Development.json` already sets the Identity issuer, the Identity link origin `https://localhost:7101` and the three Development base addresses.
4. Identity needs its side of the pair, from `identity-clients`: `Identity__Notification__*` (the handover) and `Identity__NotificationRecipients__AllowedClientIds__0=svc-notification` (the address read). Order needs `Order__NotificationContexts__AllowedClientIds__0=svc-notification` and Tenant & Merchant `TenantMerchant__NotificationRecipients__AllowedClientIds__0=svc-notification`. All three allow-lists are empty in committed configuration: never commit a client to them.

What Development does without each setting:

| Missing | Effect in Development |
|---|---|
| `Notification:Email:Provider` | Valid. The "not configured" sender refuses every message, and a notification waits for an operator (`RequiresIntervention`, code `email-provider-not-configured`, section 6). |
| `Notification__Kafka__BootstrapServers` | The three consumers are disabled with a warning: no order, payment or fulfillment email is created. Security emails still work. |
| `Notification:ServiceClient` or a base address | The matching client is the refusing adapter: every delivery that needs it is deferred (`order-unavailable`, `recipients-unavailable`, `address-unavailable`) and retried until its maximum age. |
| `Notification:DataProtection` | The framework's per-user key store is used. Keys survive a restart on the same machine only. |

## 2. Configuration

Every section is validated at startup: a host that cannot deliver safely refuses to start, with the configuration error named (never a value).

### 2.1 Required outside Development

| Setting | Why |
|---|---|
| `ConnectionStrings:NotificationDatabase` | SQL Server. Never committed. |
| `Notification:Authentication:Issuer` | Identity's public issuer, HTTPS. |
| `Notification:Email:Provider=Smtp` with `Host`, `Port`, `Security` (`StartTls` or `SslOnConnect`), `FromAddress`, `Username` and `Secret` | `DevelopmentSink` is refused. `Username` and `Secret` are set together. |
| `Notification:DataProtection:KeyDirectory` and `KeyEncryptionCertificatePath` (with its passphrase) | A shared key ring, encrypted at rest (section 12). |
| `Notification:SecurityEmails:AllowedLinkOrigins` | At least the HTTPS origin Identity's links point to. Without origins every security-email link is refused. |
| `Notification:SecurityEmails:AllowedClientIds` | `svc-identity`. Empty denies every caller. |
| `Notification:ServiceClient:*` (`TokenEndpoint`, `Issuer`, `PrivateKeyPath`) and the three `BaseAddress` values | HTTPS, with a trailing slash. |
| `Notification:Kafka:*` | A broker with mutual TLS (`SecurityProtocol` Ssl, a client certificate and key), as for every service. |

### 2.2 All settings

| Setting | Default | Notes |
|---|---|---|
| `ConnectionStrings:NotificationDatabase` | none (required) | The service's own database. Migrations are a deployment step outside Development (section 14). |
| `Notification:Database:ApplyMigrationsAtStartup` | `false` | **Development only.** Ignored outside it. |
| `Notification:Authentication:Issuer`, `MetadataAddress` | Development: `https://localhost:7101/` | Tokens are validated locally against Identity's keys. `MetadataAddress` is an optional internal address of the discovery document. |
| `Notification:Authentication:MerchantAudiences`, `CustomerAudiences`, `ServiceAudience` | `ec-merchant`, `ec-storefront`, `notification-api` | One JWT scheme per group. The three groups must be distinct: a token of one audience never reaches another group's routes. |
| `Notification:Delivery:Enabled` | `true` | The delivery worker on every instance. When it is off, due notifications wait (Warning 10110, `/health/delivery` `Degraded`). |
| `Notification:Delivery:PollInterval`, `BatchSize`, `LeaseDuration`, `MaxParallelism` | 1 s, 20, 60 s, 4 | The claim loop, on SQL Server's clock. Bounds: 100 ms to 1 min, 1 to 200, 10 s to 10 min, 1 to 32. **`LeaseDuration` must be at least twice every outbound timeout** (SMTP, and each service client's token request plus call, twice for the renewal after a `401`): a host that violates it refuses to start. |
| `Notification:Delivery:StaleAfter`, `BacklogInterval`, `ContentSweepInterval` | 5 min, 15 s, 1 min | The age at which `/health/delivery` is `Degraded` (1 min to 7 days), how often the backlog is counted (1 s to 10 min), and how often expired encrypted content is deleted (10 s to 1 h). |
| `Notification:Email:Provider` | none | `Smtp` or `DevelopmentSink`. Without it (Development only) the sender refuses every message. |
| `Notification:Email:Host`, `Port`, `Security` | none | There is no default port, because it depends on `Security`. `None` is allowed for `DevelopmentSink` only, on loopback or the Compose host `mailpit`. |
| `Notification:Email:Username`, `Secret` | none | The SMTP account. **The secret comes from the environment or a secret store only** (`Notification__Email__Secret`); no committed file holds a value, and no log or health answer prints it. |
| `Notification:Email:FromAddress`, `FromName` | none | The sender. `FromAddress` is a plain address such as `notifications@example.com` (its domain also forms the `Message-ID`); `FromName` is at most 100 characters. |
| `Notification:Email:Timeout` | 30 s | The overall bound of one send and of every command. 1 s to 5 min. |
| `Notification:Templates:DefaultCulture` | `en` | `en` or `tr`. There is no per-recipient locale. |
| `Notification:SecurityEmails:AllowedLinkOrigins` | Development: `https://localhost:7101` | Origins (scheme, host, port) a security-email link may point to. Each must be HTTPS outside Development. |
| `Notification:SecurityEmails:ConfirmationPath`, `ResetPath` | Identity's landing paths | The path a link of each purpose must have. |
| `Notification:SecurityEmails:AllowedClientIds` | empty | **Empty in committed configuration**: deployment adds `svc-identity`. Only `svc-` clients are accepted. Scope `svc.notification.security-email`. |
| `Notification:DataProtection:Provider` | `FileSystem` | The only implemented provider. |
| `Notification:DataProtection:KeyDirectory`, `KeyEncryptionCertificatePath`, `KeyEncryptionCertificatePassphrase`, `PreviousKeyEncryptionCertificatePath`, `PreviousKeyEncryptionCertificatePassphrase` | Development: optional | A directory every instance shares (a protected volume), and a PKCS#12 file that encrypts the keys at rest. The certificate must have a private key and must not be expired. The files and the passphrase are never committed. |
| `Notification:ServiceClient:*` | Development: optional | `TokenEndpoint`, `Issuer` (defaults to `Notification:Authentication:Issuer`), `ClientId` (default `svc-notification`; must start with `svc-`), `PrivateKeyPath` (a PEM file outside the repository), `KeyId`, `Timeout` (5 s; 100 ms to 30 s). A `private_key_jwt` client; one token per scope. A partial configuration is an error, not a disabled client. |
| `Notification:OrderContexts:BaseAddress`, `Timeout` | Development: `https://localhost:7106/` | Order's own HTTPS address, with a trailing slash. Scope `svc.order.notification-context`. |
| `Notification:MerchantRecipients:BaseAddress`, `Timeout` | Development: `https://localhost:7102/` | Tenant & Merchant's own address. Scope `svc.tenant-merchant.notification-recipients`. |
| `Notification:RecipientAddresses:BaseAddress`, `Timeout` | Development: `https://localhost:7101/` | Identity's own address. Scope `svc.identity.notification-recipients`. |
| `Notification:Kafka:*` | | The broker connection of the three consumers (`BootstrapServers`, security, `MessageTimeout`). Outside Development only mutual TLS is accepted, and every named file must exist. |
| `Notification:OrderConsumer:*`, `PaymentConsumer:*`, `FulfillmentConsumer:*` | topics `order.events`, `payment.events`, `fulfillment.events`; groups `notification.orders`, `notification.payments`, `notification.fulfillments`; dead letters `<group>.dlt` | The three inbox consumers (shared block, ADR-033 section 4, ADR-044 section 1): `Enabled`, `MaxProcessingAttempts` (5), retry backoff (1 s to 60 s), `ProcessedEventRetention` (30 days, never below 8), `StaleAfter` (2 min), and the supported event versions. |
| `Notification:Consumers:MaxFactAge` | 72 h | A fact older than this when a consumer applies it is staged `Suppressed` with the code `stale-fact` and never sent (ADR-044 section 4; section 7 below). |
| `Notification:RateLimiting:PermitLimit`, `WindowSeconds` | 60, 60 | A fixed window per authenticated subject on the public routes. `429` with `Retry-After`. The counter lives in each instance's memory (a production gate). Bounds 1 to 10000 and 1 to 3600. |
| Order: `Order:NotificationContexts:AllowedClientIds` | empty | **Empty in committed configuration**: deployment adds `svc-notification`. |
| Tenant & Merchant: `TenantMerchant:NotificationRecipients:AllowedClientIds` | empty | Same. |
| Identity: `Identity:NotificationRecipients:AllowedClientIds`, `Identity:Notification:*` | empty | The allow-list of the address read (`svc-notification`) and Identity's own handover client. |

Sensitive values (the SMTP secret, the key passphrase, the private key file, the connection string) are read from the environment or a secret store. A problem is reported by setting name, and the answer of a health endpoint is the status word only.

## 3. Health

Responses carry the status word only, never a description, exception or configuration. `Degraded` answers `200`. All are anonymous.

| Endpoint | Meaning |
|---|---|
| `/health`, `/health/live` | The process is alive. No dependency outage fails them. |
| `/health/ready` | The database is reachable with every migration applied, and the email configuration is **valid** (never that the provider is reachable). Kafka, the provider and the three services are never part of it. |
| `/health/delivery` | `Degraded` when the delivery worker is disabled; its last cycle failed; it has not completed a cycle within `PollInterval + LeaseDuration`; the oldest due notification has waited longer than `Delivery:StaleAfter` (the provider or a resolution service is down, or the worker cannot keep up); or any notification is `RequiresIntervention` (section 6). Never part of readiness. |
| `/health/consumer` | `Degraded` when an **enabled** one of the three consumers (`notification.orders`, `notification.payments`, `notification.fulfillments`) is not running, has not polled within its `StaleAfter`, or is retrying a message. Never part of readiness. |

## 4. Metrics and logs

**Meter `EnterpriseCommerce.Notification`.** Tags are bounded: never a notification, order, tenant, subject, address or client.

| Instrument | Tags | Meaning |
|---|---|---|
| `notification.attempts` | `outcome` | Send attempts: `accepted`, `transient`, `permanent`, `configurationerror`, `ambiguous` |
| `notification.deliveries` | `outcome` | Processed notifications: `sent`, `retry`, `failed`, `suppressed`, `fannedout`, `requiresintervention`, `discarded`, `error` |
| `notification.suppressed` | `reason` | Notifications deliberately not sent: `preference-disabled`, `recipient-ineligible`, `tenant-inactive`, `no-recipients` |
| `notification.interventions_expired` | | Notifications that waited for an operator past their maximum age and were closed (section 6) |
| `notification.security_email.handovers` | `outcome` | Handovers answered: `accepted`, `replayed`, `key-reuse`, `invalid` |
| `notification.api.rate_limited` | | Public requests refused with `429` |
| `notification.provider.duration` | | Histogram (ms): the provider's time per send attempt |
| `notification.pending`, `notification.oldest_pending_age_seconds`, `notification.requires_intervention` | | Gauges of the backlog, as the worker last observed it |

The three consumers have their own meters, `EnterpriseCommerce.Notification.OrderConsumer`, `PaymentConsumer` and `FulfillmentConsumer` (the shared block's instruments, as for the other services' consumers).

**Recommended alerts** (no exporter is wired yet; the observability phase adds one):
- `notification.requires_intervention` above 0 (section 6)
- `notification.oldest_pending_age_seconds` above 10 minutes (a provider outage, section 8)
- a sustained rise of `notification.attempts{outcome="configurationerror"}` (the credential or the TLS setup broke), or of `outcome="ambiguous"` (section 9)
- any message on a `notification.*.dlt` topic (section 7)
- `notification.interventions_expired` above 0: emails were lost because nobody acted in time
- `/health/delivery` or `/health/consumer` `Degraded` for more than a few minutes

**Log events** (10000 to 10199, each ID unique, asserted by a unit test; the ranges are 10000 to 10011 API and delivery processor, 10100 to 10114 delivery worker, 10120 provider, 10130 to 10151 service clients, 10160 event handlers; a message never carries an address, a link, a body, a token or a subject):

| ID | Level | Event |
|---|---|---|
| 10000 to 10005 | Debug to Error | Delivery processor: a processing result was discarded because the lease belonged to another worker (10000); the lease was lost (10001, Warning); a notification ended as `{Outcome}` with its code (10002); a notification was deferred (10003); a merchant parent was expanded (10004); **the sender threw: treated as ambiguous (10005, Error)** |
| 10010, 10011 | Error | API: an unhandled exception; the database was unavailable for a request (`503`) |
| 10100 | Warning | Processing a notification failed; the lease expires and it is recovered |
| 10110 | Warning | The delivery worker is disabled |
| 10111, 10112 | Warning, Error | A worker cycle failed on the database; a worker cycle failed unexpectedly |
| 10113 | Information | Expired security-email contents were deleted |
| 10114 | Warning | Notifications that waited for an operator past their maximum age were closed (`intervention-expired`) |
| 10120 | Warning | The provider did not accept a notification: outcome, bounded code and enhanced status |
| 10130, 10131 | Warning, Error | No usable notification context from Order (deferred); Order's body broke its contract (needs an operator) |
| 10140, 10141 | Warning, Error | No usable recipients from Tenant & Merchant (deferred); a body that breaks its contract |
| 10150, 10151 | Warning, Error | No usable address from Identity (deferred); a body that breaks its contract |
| 10160 | Warning | An event carries a value this version does not know: no notification is staged |

Request logs carry the method and path only, never the query string or headers.

## 5. How a notification ends

A notification is one row of `Notifications`, with its append-only `DeliveryAttempts`. Its `Status` is `Pending`, `Processing` (a worker holds its lease), `RetryScheduled`, `Sent`, `Failed`, `Suppressed` or `RequiresIntervention`.

- **`Sent` means the provider accepted the message.** It is not a delivery: no bounce or complaint feed exists (a production gate), so a mailbox that rejects the message later is invisible to Notification.
- **Retries.** A transient failure retries after 30 seconds, doubling to a 30-minute cap, with plus or minus 20 percent jitter, for at most 8 send attempts. An outage of Order, Tenant & Merchant or Identity uses the same backoff and consumes no send attempt.
- **Maximum age.** Order and merchant notifications stop being worth sending 24 hours after creation. A security email lives until the token's `expiresAtUtc`, never longer than 24 hours (`PasswordReset` 1 hour). A notification past its age is `Failed` with the code `max-age`.
- **Suppressed** is a decision, not a failure: the recipient switched the category off (`preference-disabled`), is not eligible (`recipient-ineligible`: unverified, inactive or unknown), the tenant is inactive, a tenant has no recipients, or the fact was older than `Consumers:MaxFactAge` (`stale-fact`).

## 6. Notifications that need an operator (runbook 1)

A notification is `RequiresIntervention` when retrying cannot help until a person changes something. `notification.requires_intervention` counts them, `/health/delivery` is `Degraded` while any exists, and Warning or Error events 10120, 10131, 10141 and 10151 name the cause. **It is never requeued automatically**, and **it has a deadline**: the maximum age still applies. A notification that stays unattended past it is closed as `Failed` with `intervention-expired` (event 10114, `notification.interventions_expired`) and can no longer be requeued; for a security email the user simply requests a new one.

**List them** (the oldest first; at most 50). No address or content is in this table, and the statement selects none:

```sql
SELECT TOP (50) [Id], [Kind], [LastErrorCode], [Attempts], [CreatedAt], [ExpiresAt]
FROM [Notifications]
WHERE [Status] = 'RequiresIntervention'
ORDER BY [CreatedAt];
```

**Causes, by `LastErrorCode`.** Fix the cause first; a requeue without it only repeats the failure.

| `LastErrorCode` | Meaning | What to check before a requeue |
|---|---|---|
| `email-provider-not-configured` | The host runs without an email provider (Development only) | `Notification:Email:*`. Outside Development the host refuses to start without it. |
| `smtp-auth-failed`, `smtp-auth-required`, `smtp-530`, `smtp-534`, `smtp-535`, `smtp-538` | The provider refused the credentials | The SMTP account and `Notification__Email__Secret` (section 10). A rotated or revoked credential is the usual cause. |
| `tls-failure`, `smtp-capability-missing` | TLS could not be established, or the server lacks the STARTTLS or authentication mechanism the settings require | `Notification:Email:Security`, the port and the provider's certificate chain. |
| `smtp-5xx` with an enhanced status `5.7.x`, or a rejected sender | The provider refuses the sender: an unverified sender domain, a missing SPF, DKIM or DMARC alignment, or a policy block | The verification of `Notification:Email:FromAddress`'s domain at the provider. Event 10120 carries the enhanced status. |
| `ambiguous-twice` | Two attempts ended with an unknown outcome (a timeout or lost connection after the content was sent) | **The email may already have been delivered** (section 9). Ask whether the user already has it before a requeue; requeue only if they do not. |
| `ambiguous-attempts-exhausted` | The last allowed attempt was ambiguous | The same. |
| `template-error` | A template could not be rendered for this notification's data | A deployed version defect. Fix and redeploy first: the same row renders again on the requeue. |
| `order-not-found` | Order has no such order, although an event named it | `Notification:OrderContexts:BaseAddress` (it must be Order itself), then Order's data. A wrong environment mix is the usual cause. |
| `recipient-contract-violation` | A service answered outside its contract: an order of another tenant, an invalid subject or address, or an invalid recipient list | **A tenant isolation question when the codes mention a tenant (ADR-014).** Do not requeue until Order's, Tenant & Merchant's or Identity's answer and the event are explained. Events 10131, 10141 or 10151 name the service. |

A permanent recipient failure (`smtp-550` and its relatives, `recipient-invalid`) is `Failed`, not `RequiresIntervention`: the address does not exist and nobody can fix it here.

**Requeue, after the cause is fixed.** One statement, atomic and idempotent. It changes only a notification that is still `RequiresIntervention` and **not past its maximum age** (a notification whose time is over is never requeued), makes it due now, starts a fresh send budget (the attempts so far no longer count against the limit and the backoff restarts), and records the operator in `LastErrorCode`, which the next outcome overwrites. The operator is a lower-case token of letters, digits and hyphens, at most 50 characters; anything else fails the column's check and changes nothing. It returns the number of notifications requeued (0 or 1); attempt numbers keep increasing. The tests run exactly this text, and a documentation test fails if this section and the code differ.

```sql
UPDATE [Notifications]
SET [Status] = 'Pending', [NextAttemptAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
    [SendBudgetStart] = [Attempts], [Deferrals] = 0, [LeaseOwner] = NULL, [LeaseUntil] = NULL,
    [LastErrorCode] = LEFT(CONCAT('requeued-by-', @operator), 64)
WHERE [Id] = @id AND [Status] = 'RequiresIntervention' AND [ExpiresAt] > TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
SELECT @@ROWCOUNT;
```

The requeue is recorded in the operator's change ticket: `LastErrorCode` holds the operator only until the next outcome overwrites it, and there is no audit table. A result of `0` means the notification is no longer in that state (another operator requeued it, or its time ran out). The next worker cycle claims it.

## 7. Dead-lettered events (runbook 2)

Each consumer dead-letters to `<group>.dlt`: `notification.orders.dlt`, `notification.payments.dlt` and `notification.fulfillments.dlt`. A letter keeps the original key, bytes and headers, plus `dlt-reason`, `dlt-consumer`, `dlt-source-topic`, `dlt-source-partition` and `dlt-source-offset`.

- **Inspect** with `kafka-console-consumer.sh --bootstrap-server <broker> --topic notification.orders.dlt --from-beginning --property print.headers=true`.
- **A schema failure** is a producer defect: report it to Order, Payment or Fulfillment, and never edit the message. An event with a value this version does not know is not dead-lettered; it is skipped with Warning 10160, and no notification is staged.
- **A `processing-failed` letter** is a Notification defect: fix it, then republish the letter's bytes and headers to the source topic. The inbox deduplicates the event if it was in fact applied, and a notification has a unique key per event and recipient, so a replay never sends a second email.
- **A transient failure** (SQL Server unavailable, a timeout, a deadlock) blocks the partition and is retried, never dead-lettered.
- **The stale-fact consequence.** A fact older than `Notification:Consumers:MaxFactAge` (72 hours) when it is applied is recorded as `Suppressed` (`stale-fact`) and **no email is sent**. A letter that is republished after more than 72 hours therefore produces no "your order shipped" email, on purpose: it would arrive long after the fact, and for an `OrderExpired` or `PaymentFailed` it could contradict what the customer has done since. If an old fact must still be mailed, raise `MaxFactAge` for the replay only, and restore it.
- **A replay after an upgrade:** stop every instance, reset the group with `kafka-consumer-groups.sh --reset-offsets --group notification.orders --topic order.events --to-datetime <before the change> --execute` (and the other groups likewise), then start. Facts with a record are skipped.
- **Kafka down** means no new order, payment or fulfillment emails. Security emails are unaffected. The topics' retention (7 days) bounds how long a consumer may be down before the emails would be lost; ADR-023 section 7 describes the designed backfill.

## 8. A provider outage (runbook 3)

**Symptoms:** `notification.attempts{outcome="transient"}` rises, `notification.oldest_pending_age_seconds` grows, `/health/delivery` becomes `Degraded` after `Delivery:StaleAfter`, and event 10120 names `connection-failed`, `timeout` or an `smtp-4xx` code.

- **What the system does.** Each affected notification is retried with the backoff of section 5, up to 8 sends and up to its maximum age. Nothing is lost and nothing needs an operator while the outage is short. The API keeps answering, and readiness stays green, on purpose.
- **What users see.** Order, merchant and shipment emails arrive late, in the order of their due times. A **security email** (confirmation, password reset) may arrive late or, when its token expires first, **never**: the user requests a new one. A notification that reaches 8 failed sends or its maximum age becomes `Failed` (`attempts-exhausted` or `max-age`) and **is not retried afterwards**.
- **A long outage.** After 24 hours the order and merchant emails of the outage are `Failed`. They are not requeued: a requeue works only on `RequiresIntervention`. This is deliberate (a day-old "your order was confirmed" is noise); the order history in the API still shows the notification and its failure code.
- **Do not** raise `MaxParallelism` or `BatchSize` to "catch up": the backoff already spreads the retry, and a burst can trip the provider's rate limit. A rate-limit answer (`smtp-421`, `smtp-450`, `smtp-451`) is transient and is retried.
- **After recovery** the backlog drains by itself. Watch `notification.pending` fall and `notification.oldest_pending_age_seconds` return to zero.

## 9. Ambiguous outcomes and possible duplicates (runbook 4)

SMTP cannot make delivery exactly once. A **timeout or a lost connection after the server accepted the message content** (after `DATA`) leaves it unknown whether the message was taken. The attempt is recorded `ambiguous`, and:

- the notification retries **once**, with the same `Message-ID` (`<notificationId>@<sender domain>`), so a provider or a mail client that deduplicates on it can drop the second copy;
- a second ambiguous outcome, or an ambiguous last allowed attempt, is `RequiresIntervention` (`ambiguous-twice`, `ambiguous-attempts-exhausted`);
- a worker that crashes while a send is in flight leaves the attempt `InFlight`, and the recovery counts it as ambiguous.

**A duplicate email is therefore possible, and rare.** It is documented, not a defect. A support request "I received it twice" is answered from the notification's attempts (section 11): two attempts with an `ambiguous` first one explain it. Never requeue an `ambiguous-*` notification blindly (section 6).

## 10. Rotating the SMTP credential (runbook 5)

The credential is `Notification:Email:Username` and `Notification__Email__Secret`. A change takes effect when the instance restarts: the settings are read at startup.

1. Create the new credential at the provider while the old one still works.
2. Put the new secret in the secret store or the deployment's environment, never in a file of the repository.
3. Restart the instances one at a time (a rolling restart). An instance that starts with an invalid configuration refuses to start, which shows in the rollout.
4. Watch `notification.attempts{outcome="accepted"}` rise on the new instances, and `outcome="configurationerror"` stay at zero.
5. Revoke the old credential only after every instance runs the new one.

**If the credential was revoked first,** every send answers `smtp-auth-failed` and becomes `RequiresIntervention` with that code (the alert of section 4). Fix the secret, restart, then requeue the notifications of section 6 that are still within their age: the list names them, and `Kind` tells which are security emails (their `ExpiresAt` is soon, so act first on those).

## 11. Tracing a security email that never arrived (runbook 7)

The user says "I never got the confirmation (or reset) email". Everything below works **without an address**: Notification never stores one outside the encrypted content, and no log names one.

1. **Find the handover.** Identity records every security email in its own table `SecurityEmailDeliveries` (`Id`, `UserId`, `Purpose`, `Status`, `AttemptCount`, `CreatedAt`, `ClaimedAt`, `CompletedAt`, `ErrorCategory`). **The delivery's `Id` is the `deliveryId`** and is sent as the `Idempotency-Key`. Look the delivery up there (by `UserId` and `CreatedAt`; its `Status` is `Queued`, `Dispatching`, `Sent`, `Failed`, `Dropped` or `Indeterminate`), or follow Identity's log events by `{DeliveryId}`: 3300 (queue full, dropped), 3311 (completed as a status and error category), 3312 and 3313 (retrying, retries exhausted), 2122 (handed to Notification with the HTTP status), 2123 and 2124 (Notification unreachable, unknown outcome). A delivery that is not `Sent` never reached Notification or was not accepted: that is Identity's side. The notification's key is `security:svc-identity:<deliveryId>`.
   ```sql
   SELECT [Id], [Kind], [Status], [Attempts], [LastErrorCode], [CreatedAt], [SentAt], [CompletedAt], [ExpiresAt]
   FROM [Notifications] WHERE [IdempotencyKey] = CONCAT('security:svc-identity:', @deliveryId);
   ```
   No row: the handover never reached Notification (Identity's handover failed as transient, or the allow-list denied it; `notification.security_email.handovers` and Identity's logs show which).
2. **Read the attempts.**
   ```sql
   SELECT [Number], [StartedAt], [CompletedAt], [Outcome], [ErrorCode], [DurationMs] FROM [DeliveryAttempts] WHERE [NotificationId] = @id ORDER BY [Number];
   ```
3. **Read the status.**
   - `Sent`: the provider **accepted** it at `SentAt`. The message left Notification; look at the provider's own logs (by `ProviderMessageId`, which the row holds), the recipient's spam folder, and the sender domain's SPF, DKIM and DMARC.
   - `Pending` or `RetryScheduled`: it is still being tried (section 8).
   - `Failed` with `max-age`: the token expired before the provider accepted it. The user requests a new email.
   - `Failed` with `content-unavailable`: the encrypted content could not be read (section 12): the key ring changed or was lost. The user requests a new email.
   - `Failed` with a `smtp-5xx` code: the recipient address was refused by the provider.
   - `RequiresIntervention`: section 6.
4. **Follow the logs** by the `NotificationId` or the correlation ID: events 10002 (ended), 10003 (deferred) and 10120 (provider refusal) carry them, and none carries an address.

## 12. Data Protection keys: rotation and loss (runbook 6)

The recipient and link of a security email are encrypted with ASP.NET Core Data Protection (application name `EnterpriseCommerce.Notification`) and kept in `ProtectedContents` until the terminal state or the notification's expiry. The key ring is the directory `Notification:DataProtection:KeyDirectory`, shared by every instance and encrypted at rest with the certificate `KeyEncryptionCertificatePath`.

- **Key rotation is automatic.** The framework adds a new key before the active one expires (90 days by default) and keeps old keys to decrypt old content. **Never delete a key file** to "clean up".
- **Rotating the certificate** is supported by `Notification:DataProtection:PreviousKeyEncryptionCertificatePath` (and `PreviousKeyEncryptionCertificatePassphrase`). Without it, keys that the old certificate protects cannot be read, and the pending security emails fail (`content-unavailable`). Procedure: (1) put the new certificate in `KeyEncryptionCertificatePath` (new keys use it) and the old one in `PreviousKeyEncryptionCertificatePath`, on every instance; (2) roll the instances; (3) keep the previous certificate configured until every key it protects is retired and every security email encrypted under it is past its maximum age (24 hours); keys last 90 days by default, so plan for that period, or leave it configured until the next rotation; (4) then remove the previous setting and destroy the old file. The previous certificate needs a private key but may be expired; the active one must be valid, and an **expired active certificate** stops the host from starting (the error names the setting). A previous certificate without an active one is refused. An integration test writes a ring under certificate A and reads it after switching to B with A as previous.
- **Loss or replacement of the key ring.** Pending security emails cannot be decrypted. Each becomes `Failed` with `content-unavailable`, event 10002 and the metric `notification.deliveries{outcome="failed"}`; their rows hold no content, and **the user requests a new email**. No credential is exposed, none is recovered. Order and merchant notifications are unaffected: they hold no encrypted content.
- **Instances that do not share the directory** produce the same symptom intermittently: one instance accepts a handover and another cannot read it. A `content-unavailable` that depends on the instance is a deployment error, not a key loss.
- **Back up** the key directory and the certificate with the same care as a signing key, and separately from each other.

## 13. Retention

| Data | State |
|---|---|
| Security-email recipient and link (`ProtectedContents`) | **Implemented.** Deleted in the transaction of the terminal transition, or by the sweep at the notification's expiry (`Delivery:ContentSweepInterval`, event 10113). |
| Notifications waiting for an operator | **Implemented.** Closed as `Failed` at their maximum age (section 6). |
| Processed events (`ProcessedEvents`) | Cleaned by age by the shared block (`ProcessedEventRetention`, 30 days, never below 8). |
| `Notifications`, `DeliveryAttempts` | **Gate, not implemented.** Proposal: 12 months after `CompletedAt`, to be confirmed by the owner before production. Until a job exists they grow without bound. |
| `PreferenceChanges` (audit) | **Gate, not implemented.** Proposal: 24 months. |
| `NotificationPreferences` | Kept while the subject exists. Account-deletion handling is a gate. |

A sent security-email notification holds no content after its terminal state, only the metadata above.

## 14. Migrations and rollback

- Migrations are applied as a deployment step outside Development:
  ```bash
  dotnet tool run dotnet-ef database update --project src/Services/Notification/EnterpriseCommerce.Notification.Infrastructure --startup-project src/Services/Notification/EnterpriseCommerce.Notification.Infrastructure
  ```
  The connection comes from `EC_NOTIFICATION_DESIGN_CONNECTION` or `--connection`.
- **`Down` refuses** (errors 50400 and 50403) while any notification, preference or processed-event record exists, so a rollback never discards notification facts.
- A restart loses nothing. Every notification is a row with a due time and a lease: a crashed holder's notifications are claimable after the lease, and an `InFlight` attempt then counts as ambiguous (section 9). Every outcome write is conditional on the lease owner, so a worker that lost its lease discards its result.

## 15. Production activation and rollback (runbook 8)

**Gates that must be closed before Notification serves production traffic.** The design and its evidence are in [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md) section 11.

- [ ] An SMTP provider account and credentials in the secret store; the sender domain verified, with SPF, DKIM and DMARC published and aligned.
- [ ] Bounce and complaint feedback (webhooks or a feed). Without it no `Delivered` state exists, and a dead address keeps being tried within the retry limits.
- [ ] A shared Data Protection key directory and certificate, with the rotation and backup procedure of section 12 rehearsed.
- [ ] The retention jobs for notifications, attempts and preference audits (section 13), with the policy confirmed.
- [ ] Alerts on `RequiresIntervention`, the oldest pending age and the three dead-letter topics (section 4).
- [ ] Kafka over mutual TLS with replication for the three consumer groups and their dead-letter topics (local values are replication factor 1).
- [ ] A distributed rate limiter, or the Gateway's, in front of the public routes (the service's own limiter counts per instance).
- [ ] The allow-lists, each operated and empty in committed configuration: `svc-identity` at Notification (`Notification:SecurityEmails:AllowedClientIds`), `svc-notification` at Order, Tenant & Merchant and Identity.
- [ ] A privacy review of Identity returning an address to `svc-notification` (a deliberate, narrow exception to "verdict, never address").
- [ ] CI verification of every suite, including the end-to-end projects.

**Rollout order outside Development: Notification before Identity.**

1. Create `svc-notification` and `svc-identity` at Identity, and add the allow-list entries at Order, Tenant & Merchant and Identity (the address read).
2. Deploy and migrate Notification with the settings of section 2.1. Check `/health/ready`, `/health/delivery` and `/health/consumer`.
3. Create the three dead-letter topics if the broker predates Phase 10.
4. Send one test through the provider to an address you control, and read the attempt (section 11).
5. Only then deploy Identity with `Identity:Notification:*`. **Outside Development Identity refuses to start unless `Identity:Notification` is configured** (`BaseAddress`, `TokenEndpoint`, `Issuer`, a `svc-` `ClientId` and `PrivateKeyPath`; `SecurityEmailSetup`), and there is no other dispatcher. It does not check that Notification is reachable: an unreachable Notification makes the handover fail as transient (see Rollback).

**Rollback.** If Notification is removed, down or rolled back, Identity's handover fails as **transient**: no `Sent` is recorded, the user's response stays neutral, and the user requests a new email once Notification is back. No credential is lost, because none lives outside Notification's encrypted window. Order, Payment and Fulfillment are unaffected: Notification only consumes their events, and the topics' retention holds them while it is away (section 7). Rolling back a migration is refused while data exists, as for every service.
