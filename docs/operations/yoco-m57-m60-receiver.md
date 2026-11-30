# Yoco M57-M60 receipt-only receiver

Status: IMPLEMENTED in source; deployment, migration, provider and release
operations remain separately authorized. This document authorizes no production
operation.

## Scope

The M57-M60 receiver is the existing API Dockerfile and Render web service,
compiled with `YOCO_CUTOVER_M57_M60`. It uses the existing durable
`AbpBackgroundJobs` inbox and the same signed Yoco webhook endpoint as the
compatibility receiver. It cannot process payments, create checkouts, approve
members, replay payments, or perform network writes. It accepts only the exact
M57-M60 migration histories and returns business writes as unavailable.

This is a build selection, not a second service. Do not create a new Render
service, database, webhook endpoint, feature-flag platform or migration path.

## Artifact identity

The compiled receiver carries the assembly marker `M57-M60`. The public response
header is:

```text
X-Aqua-Yoco-Receiver: M57-M60
```

The protected readiness response identifies the exact compiled entry assembly
with `receiverAssemblySha256` (the actual SHA-256, never a caller echo), the
applied migration count, `receiptStore=ReadVerifiedAndWritable` and
`restrictedOperations=ReceiptOnly`.

The ordinary FullV2 artifact has no receiver marker and reports `FullV2`. An
unset `AQUA_API_ARTIFACT` builds FullV2 by Dockerfile default.

## Ten-step operator sequence

1. **Confirm authority and prerequisites.** Obtain separate authorization for the
   deployment, any migration and any provider callback test. Keep Render
   maintenance, auto-deploy and Blueprint synchronization off. Preserve the
   existing database, Redis, ingress, TLS and Yoco signing credentials. Do not
   create a service, database or paid resource.

2. **Select the receiver build.** In the existing Render API service set
   `AQUA_API_ARTIFACT=M57-M60` for the manual deployment. The Dockerfile maps it
   to `-p:DefineConstants=YOCO_CUTOVER_M57_M60`; an invalid value fails the build.
   `render.yaml` declares this key with `sync: false`; the value is selected in
   Render and is not silently replaced by a Blueprint sync.

3. **Record the expected identity.** From the reviewed candidate, record the
   40-character deployment revision and the SHA-256 of the published
   `AqualLifeStyle.Web.Host.dll`. The receiver must report that same digest. Do not
   derive the digest from a mutable environment value or from an earlier image.

4. **Deploy the selected artifact.** Use the existing API Dockerfile/runtime
   target. Set `App__YocoCutover__Enabled=true` and leave
   `App__YocoCutover__OperatorUserId` unset. Keep
   `App__WeeklyCommissions__Enabled=false`,
   `App__AQGreenV2__Commissioning__Enabled=false`,
   `App__AQGreenV2__VerificationEmail__Enabled=false` and every existing generic
   automation/worker/financial hold false. Wait until every old instance has been
   replaced and drained; HTTP middleware alone cannot fence an old binary or a
   direct database writer.

5. **Prove startup identity and hold.** `GET /api/health` must return 200 with
   `X-Aqua-Yoco-Receiver: M57-M60` and `paymentAvailability=Held`. A 503,
   `Available`, missing header or `FullV2` header is a stop condition. Do not
   proceed while an old instance remains reachable.

6. **Prove protected readiness.** Obtain a GitHub OIDC token only through the
   existing `aqua-deployment` production-release workflow. Call
   `GET /api/deployment-readiness?expectedRevision=<40-hex>&expectedReceiverSha256=<64-hex>`.
   A successful response is `aqua.yoco-receipt-readiness` version 1 with
   `mode=M57-M60`, the actual `receiverAssemblySha256`, an
   `appliedMigrationCount` of 57, 58, 59 or 60,
   `receiptStore=ReadVerifiedAndWritable` and `restrictedOperations=ReceiptOnly`.
   Missing/invalid OIDC identity, a digest mismatch, an unsupported history, a
   read-only/unverified store or a capacity breach must return 401, 403 or 503.
   Never place the token in logs, source, URLs retained as evidence or chat.

7. **Verify receipt-only capture.** Perform only a separately authorized signed
   callback delivery. Confirm a valid signed request is durably stored before the
   HTTP 200, an identical retry does not create a second receipt, a conflicting or
   invalid signature is rejected, and business writes return 503. Do not create a
   synthetic live payment or mutate provider state. Do not print event bodies or
   payment identifiers in reports.

8. **Apply or restart through M57-M60.** The receiver accepts exactly the compiled
   histories at counts 57, 58, 59 or 60: M57 is
   `20261125202325_UseLiveEntryParticipationUniqueIndex`, M58 is
   `20261128123707_AddAQGreenAdministratorAdmission`, M59 is
   `20261128142657_GuardAQGreenHistoricalReviewCancellation` and M60 is
   `20261128175927_BindVerifiedAQGreenHistoricalCounts`. Applying M58-M60 remains
   a separately authorized migration operation and does not require a different
   receiver build. M56 or any unknown history must fail startup with
   `YOCO_CUTOVER_SCHEMA_NOT_SUPPORTED`. After an authorized restart, repeat steps
   5 and 6 and confirm existing receipts remain and duplicate delivery is exact.

9. **Revert to FullV2.** After the receiver window and only with the separately
   authorized full-V2 release, set `AQUA_API_ARTIFACT=FullV2` (or remove it) and
   deploy the ordinary artifact. Keep the cutover setting and phase per the
   full-V2 runbook; do not disable cutover while events or a fence remain. Verify
   `X-Aqua-Yoco-Receiver: FullV2`, ordinary health and protected readiness. Do not
   roll the database back below M60 or delete receiver rows.

10. **Preserve receipts and stop on uncertainty.** Retain the inbox, control row,
    original bytes, signature evidence, deployment identity and readiness output
    under existing custody. Never delete or truncate `AbpBackgroundJobs`, replay
    without authoritative reconciliation, or turn an unavailable store/history
    into a healthy-looking default. If write capability is unverified, the store
    exceeds 10,000 protocol rows, the schema is not the exact supported history,
    or any instance remains mixed, stop with the fence held and escalate.

## Verification boundary

Source and local tests can establish the compiled marker, startup at M57, restart
at M60, header/health behavior, receipt dedupe, invalid-signature rejection,
business-write fencing and fail-closed startup. They do not establish the Render
deployment, production OIDC identity, live provider behavior or a production
receipt. Those require separately authorized operational evidence.
