# Aqua Lifestyle deployment

The current production target is:

```text
Browser
  ├─ Vercel edge → Next.js
  └─ Render proxy/TLS → ABP API → PostgreSQL
                                  └→ Redis distributed cache
```

Render and Vercel provide the public reverse-proxy and TLS layers. Do not expose the local Compose ports directly to the internet.

### Qualified automatic release (activation blocked)

The [safe automatic deployment runbook](operations/safe-automatic-deployment.md)
defines the single qualified main release path, immutable source evidence,
standing unattended policy, sequential Render/Vercel readiness and rollback.
Qualified main merges require no additional human release approval or per-release
token; normal PR review remains merge governance. A qualified bootstrap, main-only
credential environment and one-time standing activation setup remain prerequisites.
It is not enabled by this change. Current live provider settings do not meet its
recovery-only admission profile. Keep Render auto-deploy and Blueprint sync off;
do not reconnect Vercel Git or deploy the current merge as part of implementation.
Deployment does not authorize operational activation. This bounded runbook takes
precedence over the generic initial-setup instructions below for current releases.

## Local Docker environment

1. Copy `.env.example` to `.env`.
2. Replace `POSTGRES_PASSWORD` and `JWT_SECURITY_KEY` with generated values.
3. Run `docker compose up --build`.
4. Open the web application at `http://localhost:3000` and API health at `http://localhost:21021/api/health`.

Compose runs one process per service: PostgreSQL, Redis, migrations, API, and Next.js. PostgreSQL and Redis data use named volumes. Containers communicate over `aqualifestyle-network` using service names, never `localhost`.

## Render API

Create a Blueprint from the repository-root `render.yaml`. Before the first deploy, Render prompts for:

- `App__ServerRootAddress`: the final Render API URL with a trailing slash.
- `App__ClientRootAddress`: the final Vercel production URL with a trailing slash.
- `App__CorsOrigins`: the allowed Vercel origins, comma-separated and without paths.

The Blueprint describes the Docker API, PostgreSQL, and Redis. For the current controlled transition it leaves automatic deployment off and the pre-deploy command empty. Blueprint automatic synchronization must remain disabled. Schema changes require separate authorization; the compatible recovery schema requires no migration. The API build accepts `AQUA_API_ARTIFACT=FullV2` by default; the separately authorized receiver selection `M57-M60` is described in the [M57-M60 receiver runbook](operations/yoco-m57-m60-receiver.md). The free data plans are suitable for evaluation; upgrade them before relying on production availability or retention guarantees.

For a fresh production database, set the secret `AQUA_INITIAL_ADMIN_PASSWORD` before the first migration. It must contain at least 16 characters with uppercase, lowercase, number, and special characters. It is used only to create missing initial administrators and does not rotate existing accounts. Follow [administrator access security](administrator-access-security.md) to replace the bootstrap credential immediately and verify session invalidation.

The API runtime uses the slim Debian ASP.NET image and its built-in non-root `app` user. It also carries the migrator for separately authorized schema operations; the current production deployment must not execute it.

Render supplies `DATABASE_URL`; the application converts it to the Npgsql keyword format without logging credentials. Redis is supplied through `Redis__Configuration` and becomes ABP's distributed cache backing implementation.

### Bird transactional email

Registration verification, password resets, enquiry responses, and confirmed
AQGreen or Onyx payment notices use Bird's Email API. Before enabling the
feature, use Bird's current [Email API send-message reference](https://bird.com/en-us/docs/api/reference/create-email-message),
not the older Channels API documentation:

1. In Bird, add `aqualifestyleclub.co.za` as the sending domain. Add every DNS
   record Bird provides (domain verification, SPF, DKIM, bounce, and tracking)
   in Vercel DNS, because Vercel is the domain's authoritative DNS provider.
   Wait until Bird shows all required checks as verified.
2. Create a least-privilege Bird API key for email sending. A current key has a
   `bk_{region}_...` format; the API selects its regional host from that prefix.
3. In Render's API service, enter `Bird__ApiKey`, `Bird__FromEmail`, and
   `Bird__ReplyToEmail` directly as secret values. Set `Bird__FromName` to the
   customer-facing sender name. No Bird workspace or channel ID is required by
   this API.
4. Inspect aggregate pending/stale outbox counts through approved read-only access.
   Record an approved UTC delivery cutoff in `Bird__DeliveryNotBeforeUtc` (ISO8601
   ending in `Z`). Messages created before that boundary remain unchanged and
   unsent, including stale claims. Do not backdate it to release the backlog.
   Set `Bird__Enabled=true` only in the separately reviewed provider transition;
   do not enable Blueprint synchronization. Production startup
   deliberately fails if transactional email is enabled with incomplete values,
   or if it is disabled while verification is required.
5. Use an approved internal test account and mailbox for the delivery check.
   Provider acceptance alone does not prove delivery; confirm receipt separately.

The API stores delivery intent in `TransactionalEmailOutboxMessages` in the same
transaction as the business change. Pending message bodies use ASP.NET Core Data
Protection with the shared persisted key ring described below; the worker
unprotects them only when constructing the provider request. Rows created before
this protection was deployed retain their unprefixed plaintext format and remain
deliverable during rollout, while new rows use an explicit versioned envelope.
A worker retries pending records with capped
backoff. Inspect pending rows by status, attempt count, next-attempt time, and the
redacted last-error summary; never copy stored token-bearing message bodies into
logs or support tickets. Loss of the Data Protection key ring makes protected
pending messages undeliverable, so database and key-encryption certificate backup
and rotation procedures must preserve all keys until no pending retries use them.
Bodies are cleared after Bird accepts a message for
delivery; this does not prove final delivery to the recipient. Terminally failed
records redact the recipient, subject, and bodies while retaining
only the operational metadata needed to diagnose the failed intent. Support staff
must create a new email intent after correcting the cause; terminal messages cannot
be replayed from retained customer content. The worker
sends the durable outbox key in Bird's `Idempotency-Key` header. Bird replays the
original response for a matching request during its documented idempotency window
(three hours by default), closing the normal accept-then-crash retry gap. The
database's unique outbox key permanently prevents duplicate business intents.
This is still not an indefinite exactly-once guarantee: a lost success followed
by a retry after Bird's window can send again. Database-backed claim tokens ensure
that only one API worker sends an eligible row at a time, and abandoned claims are
eligible for recovery after ten minutes. Final delivered, bounced, or rejected
outcomes are not retained until Bird delivery webhooks are implemented.

To rotate the API key, create the replacement in Bird, update
`Bird__ApiKey` in Render, redeploy and verify delivery, then revoke the old
key. Never place keys in source files, Vercel variables, screenshots, commits,
logs, or documentation. Existing confirmed users remain confirmed. Existing
legitimate unconfirmed users must use the generic resend-verification flow; no
bulk auto-confirm migration is performed.

### Yoco programme payments

Yoco credentials belong only in the Render API service. They must never be
added to Vercel, a `NEXT_PUBLIC_*` variable, source control, screenshots, or
application logs. The hosted Checkout API does not require a public key in the
frontend.

Account verification and password-reset tokens use the ASP.NET Data Protection
key ring persisted in the shared `DataProtectionKeys` database table. Its XML is
encrypted with the server-only PKCS#12 certificate supplied through
`DataProtection__CertificateBase64` and `DataProtection__CertificatePassword`.
The API accesses this table through its dedicated, non-tenant
`DataProtectionKeyDbContext`; schema ownership remains in the existing
`AqualLifeStyleDbContext` migration stream. Do not create a separate migration
history or run migrations from the dedicated runtime context. The dedicated
context resolves the host `ConnectionStrings:Default` value from the same Web
Host configuration root used to configure ABP's default host database; it does
not follow tenant-specific connection overrides.
The API health response reports Data Protection key-store readiness separately
from general database connectivity without reading key XML or creating keys.
Set both secrets directly in Render before deployment and retain the certificate
while any key encrypted by it remains in the table. The Render pre-deploy
migrator must complete before API instances start. Preserve the table and
certificate during rollback, backup, restore, and database replacement;
deleting either invalidates every outstanding account email link.

Rotate the certificate with an overlap deployment: move the old certificate
and password to `DataProtection__PreviousCertificateBase64` and
`DataProtection__PreviousCertificatePassword`, install the new certificate in
the primary settings, then deploy. Keep the previous certificate configured
until every key it encrypted has expired from the key ring; only then remove the
two previous-certificate settings. Never replace the primary certificate
without this overlap.

Anonymous resend-verification and password-reset requests are limited to ten
requests per source address in ten minutes and one accepted email per account
and purpose every thirty minutes. Preserve Render's forwarding headers so the
API receives the original client address rather than grouping all traffic under
the proxy address. Unrestricted proxy trust is enabled only when Render's
platform-provided `RENDER=true` setting confirms that the API port is isolated
behind Render's managed ingress, and only one forwarded hop is processed.

Create an immediate log alert for
`EmailOperationsAlert AlertType=terminal_email_delivery_failed`. The event is
emitted once when an outbox message exhausts its delivery attempts and contains
only the outbox ID, notification type, tenant ID, and attempt count. Investigate
the corresponding redacted outbox record without logging or exporting message
content. Delivery is at least once so a crash cannot permanently lose the alert;
deduplicate repeated alerts by outbox ID.

Before deploying the payment branch:

1. Rotate any key that has been pasted into chat, email, an issue, or a terminal
   transcript shared with another person.
2. In the Yoco App, open the Checkout API integration and copy a new **Test
   secret key**. Test keys begin with `sk_test_`.
3. For checkout-only testing, set `Yoco__SecretKey` to the test secret and
   `Yoco__Mode` to `test`. A matching `Yoco__WebhookSecret` is required for the
   coordinated payment-testing startup.
4. Under separate authorisation, register one test webhook for
   `https://aqualifestyle-api.onrender.com/api/payments/yoco/webhook`. The Yoco
   registration response returns a `whsec_` verification secret only once; save
   it directly into the secret store and set `Yoco__WebhookSecret`.
5. Deploy only when authorised, with Blueprint synchronization still disabled.
   A signed test callback validates its checkout references, amount, currency and
   purpose but creates no business payment, approval eligibility, obligation
   settlement or placement. Its response includes `X-Aqua-Test-Payment: true`
   and `X-Aqua-Business-Payment-Applied: false`. Checkouts remain unconfirmed;
   do not present them as settled historical evidence.

The API rejects a mode/key mismatch: `test` requires `sk_test_`, while `live`
requires `sk_live_`. A successful browser redirect is not proof of payment;
test callbacks cannot activate participation or financial qualification. Live
payment confirmation is a separate operation and never substitutes for required
AQGreen Area approval.
The webhook signature uses the raw body, `webhook-id`, and
`webhook-timestamp`, and rejects notifications more than three minutes old.
See `docs/development/payment-testing.md` for the disposable-data test order,
contract diagnostics, administrator recovery permissions, and the boundary of
what can be verified with a registered test webhook.

Live Mode is not authorized during the current testing phase. For a separately
authorized future live release, first verify `https://www.aqualifestyleclub.co.za` in Yoco.
Create a live webhook, then update all three Render values together to the live
secret key, the live webhook's verification secret, and `live`. Keep the test
and live webhook secrets separate. Do not reuse the test webhook secret in live
mode.

The Render pre-deploy migrator is deliberately empty for this release. Do not run
migrations from a workstation or restore an automatic migration hook. Confirm the
existing separately verified schema is compatible before deployment.

During the current Test Mode transition keep `App__FinancialOperations__Enabled`,
`App__WeeklyCommissions__Enabled`, `App__EntryMonthlyObligations__Enabled` and
`App__BackgroundJobs__Enabled` false. The first also denies manual commission
calculation, release and payment recording. Production startup rejects enabling
these paths with Test Mode. Demo/pilot, startup seeding and D10 commissioning stay
disabled. See the [bounded transition worklog](exec-plans/active/provider-test-operational-transition.md)
for the deployment ordering and outstanding operator prerequisites.

### Payment operations alerts

The API emits structured JSON events whose message begins with
`PaymentOperationsAlert`. It never includes webhook bodies, signatures, customer
IDs, payment amounts, checkout URLs, or credentials. Current alert types are:

- `yoco_webhook_processing_deferred`: authenticated delivery could not complete
  and Yoco should retry;
- `yoco_webhook_signature_rejected`: signature validation failed;
- `yoco_webhook_payload_rejected` and `yoco_webhook_validation_rejected`: a
  signed or unsigned request was malformed or failed authoritative validation;
- `yoco_payment_monitor_failed`: the stale-checkout monitoring query failed;
- `stale_yoco_checkouts`: aggregate AQGreen and Onyx checkout counts remain
  awaiting confirmation beyond the operational threshold.

The monitor scans every 15 minutes and treats a checkout as stale after 60
minutes. Override these values through
`Yoco__Monitoring__ScanIntervalMinutes` and
`Yoco__Monitoring__StaleCheckoutThresholdMinutes`; both must be positive whole
minutes. A stale checkout does not prove that payment succeeded. Operations must
compare it with Yoco before changing any programme state.

Render's normal email/Slack notifications cover Render service events, not
application log patterns. To turn these signals into human notifications:

1. In the Render workspace, open **Integrations → Log Streams** and connect an
   HTTPS or syslog destination such as Better Stack, Datadog, or Papertrail.
2. In that destination, create an immediate alert for
   `AlertType=yoco_webhook_processing_deferred` and
   `AlertType=stale_yoco_checkouts`, plus
   `AlertType=yoco_payment_monitor_failed`.
3. Create a rate-based alert, rather than one notification per request, for the
   signature and validation rejection event types.
4. Send alerts to the monitored club operations email or Slack channel and run a
   test-mode payment to verify delivery end to end.
5. Until a log destination is connected, search Render logs for
   `PaymentOperationsAlert` at least daily and manually reconcile every stale
   checkout.

### AQGreen migration rollback safety

Before applying migration `20260726162000_AddAQGreenSingleJoiningPayment`
in any environment, ensure a verified database snapshot or other restorable
backup exists. The `Down()` path is deliberately blocked once AQGreen payment
checkouts or confirmed joining payments exist, because a partial downgrade
could falsify financial history. If a downgrade becomes operationally
necessary after such records exist, restore the database from the snapshot
taken before the upgrade; the migration cannot safely reconstruct the
original values on its own.

## Vercel frontend

Import the repository and set the project Root Directory to `AqualLifeStyle/9.4.2/aqua-frontend`. Configure these Vercel environment variables separately for Preview and Production:

- `NEXT_PUBLIC_ABP_API_URL`: the matching Render API origin, without a trailing slash.
- `NEXT_PUBLIC_DEFAULT_TENANT_NAME`: normally `Default`.
- `NEXT_PUBLIC_MONITORING_ENDPOINT`: optional browser telemetry collector.
- `NEXTAUTH_SECRET`: a server-only random value of at least 32 characters.

`NEXT_PUBLIC_*` values are embedded during `next build`; changing them requires a new Vercel deployment. Do not put secrets in public variables.

Do not add a frontend registration flag. Registration availability comes from the live Area-scoped ABP setting `Abp.Account.IsSelfRegistrationEnabled`, which defaults to enabled for active Areas. An Area can explicitly disable customer self-registration when it requires managed registration. Changing an Area setting changes the sign-in and sign-up experience without rebuilding the frontend, while server-side checks continue to enforce the same value.

Migration `20260722161500_EnableCustomerSelfRegistrationByDefault` changes existing active Area settings to `true` once. It does not continually overwrite later administrator changes.

## GitHub Actions

`ci.yml` is the required pull-request check. It builds and tests .NET, runs frontend lint/type/tests/build, and builds both Docker images without publishing them. Configure branch protection on `main` to require all three jobs.

`publish-images.yml` publishes immutable versioned API and web images to GHCR only for semantic-version tags such as `v1.2.0`. Add repository variables `PRODUCTION_API_URL` and `DEFAULT_AREA_NAME` before publishing the optional web image. The workflow produces semantic-version, commit-SHA, SBOM, and provenance metadata; `latest` remains only a convenience tag for stable releases.

For the current Render/Vercel setup, use their Git integrations for deployment and GitHub Actions for validation. This avoids long-lived Render or Vercel deployment tokens in GitHub. If deployment is later moved to prebuilt registry images, add a protected GitHub Environment with required reviewers rather than deploying directly from the build job.

## Production requirements

- Keep all secrets in Render/Vercel environment settings or a managed secret store.
- Keep API containers stateless. Add external object storage before introducing durable uploads.
- Logs are written to stdout; production API and migration logs are newline-delimited JSON.
- `/api/health` reports PostgreSQL and Redis readiness and returns HTTP 503 when either configured dependency is unavailable.
- Graceful shutdown is provided by the .NET and Node container entrypoints.
- Version deployments with semantic versions or dated releases; do not deploy an unqualified `latest` tag.
