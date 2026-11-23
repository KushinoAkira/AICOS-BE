# Table CRUD local runtime - 23 November 2026

Status: **PASS runtime smoke (13 check groups)**. This follows the user's separate runtime approval after the eight-file SQL gate. It is not a production-ready or physical-device E2E claim.

## Exact scope and execution

- Docker Engine 29.7.2; existing PostgreSQL container/cluster 7703616372368646182 verified after Docker restart.
- All 31 Ordering/Kitchen schema/data fingerprints matched the saved SQL-gate snapshot before starting applications.
- Three immutable images built from this integration worktree:
  - Ordering: sha256:73273c24e600fc2707aa11b117eaa3ccd246366c5351d84d96661057a6f594a1
  - Kitchen: sha256:b2fd87759f0c398f9d4d3615247ddd25f4ba8f6b4259564b8b73fbc1c1defbfa
  - Payments: sha256:40a6e7affcbfbda5fbfbeca31bb53b5a3622941d60604790be7ef2df2baa6cce
- Existing Redis, Identity, Menu and Table were started without recreation.
- Kitchen replaced with cancellation guard ON first.
- Ordering replaced with cancellation/discount guards ON, API capture and cancellation dispatcher OFF.
- Payments replaced with the matching source/image preserving all its existing environment, including Billing settings and provider flags.
- Only after both guards/readiness passed, Ordering replaced again to enable cancellation capture/dispatcher and manual discount API.
- Existing Gateway started unchanged. Old replaced containers remain stopped; none were removed.
- No other service/stack was started or recreated. No commit/push or PR merge.

Runtime script and build manifests are local operational artifacts under %TEMP% (aicos-crud-runtime*.mjs / aicos-crud-runtime-images.json), not a generic rerunnable deployment tool. Do not rerun the activation script over the now-running services. Safe identifiers/results are in TABLE_CRUD_LOCAL_RUNTIME_RESULT.json.

## Settings and credentials

Ordering: SessionDiscount Enabled/GuardEnabled=true; OrderCancellation Enabled/GuardEnabled/DispatcherEnabled=true. Kitchen: OrderCancellation GuardEnabled=true. The guard-only Ordering stage preceded enabling capture.

A separate random cancellation key is protected by DPAPI CurrentUser with private directory ACL at %LOCALAPPDATA%/AICOS/order-cancellation-local/machine-key.dpapi. It differs from the existing Billing/JWT key. Plaintext exists only in memory and normal protected Docker runtime configuration, not source/Git/command arguments/logs. Do not publish docker inspect Env or merged Compose secrets.

All old DB passwords, JWT issuer/audience/signing key, ports, networks and unrelated environment settings were compared and preserved. MigrateOnStartup=false, Seed DemoPlans=false, BackgroundJobs ExpiryEnabled=false and Barista print worker=false remain. Ordering Apriori BackgroundEnabled=false was added to pause the background miner. No GRANT, migration, seed, password/role change, provider activation, fake JWT or login request ran.

Kitchen Admission/CupServing/TableTransfer dispatchers retain their previous OFF settings. This gate does not enable their broader recovery/transfer features. Cash/QR/Billing/CashierShift settings remain as previously configured; no real payment is tested by this gate.

## Verification

The 13 groups include configuration/target checks, ordered startup and:
- Six service health/live and health/ready endpoints: 200.
- Gateway root and health/live: 200; metadata routes to all six services: 200.
- Ordering OpenAPI contains cancellation and manual-discount routes.
- Gateway GET cancellation, discount, bill and Barista endpoints: 401 without JWT and with invalid JWT.
- Existing Billing machine occupancy GET: 401 without key / 200 with the existing key. No internal cancellation POST was used as a credential test.
- Six databases have unchanged row fingerprints during the corrected GET-only smoke window.
- A separate final comparison confirms all 31 Ordering/Kitchen schema/data fingerprints match the saved pre-start SQL-gate snapshot.
- Three new CRUD audit/journal/receipt tables remain empty; all 18 pre-existing Bill events remain delivered, no pending event/lease was introduced.
- Other containers retain identity/image/start time/state; retained old application containers stay stopped.

The first runner did not persist its four other database pre-start fingerprints before an incorrect Gateway probe stopped the run. Thus only Ordering/Kitchen have a saved comparison across startup; all six have evidence across the corrected smoke window. Do not claim all six were compared across startup.

No authenticated business GET, account login/JWT creation, POST/PUT/PATCH/DELETE, real cancellation, discount, payment or session closing. Earlier isolated write E2E remains the evidence for those behaviors, not this local smoke.

## Diagnosed runner stops (not hidden as PASS)

1. The initial PowerShell build wrapper treated Docker progress stderr as a terminating error. No app started; rebuilt through a child-process runner using the actual exit code. All three builds exited 0.
2. Initial runtime preflight omitted docker exec -i, so psql received no stdin. It stopped before service startup; fixed stdin transport without dropping the target guard.
3. Redis equality was incorrectly required for Gateway, which has no Redis configuration/dependency. Required shared JWT remains checked for Gateway; Redis consistency remains required for DB services.
4. A guard initially required zero total Bill events. Read-only review found 18 historical events, all ACKed with zero pending/lease. The corrected guard requires zero undelivered; no history was deleted.
5. Gateway /health/ready returned 404 because source maps only /health/live. The application was already running. Stopped further activation, verified source, then ran a separate GET-only verification using the correct route. No Gateway code/restart/security change.

The safe report preserves these notes and the initial failed phase; do not describe every attempt as successful.

## Prior test checkpoint

- Flutter full: 752 PASS / 10 SKIP; analyzer 0 issues.
- Backend focused: 51 PASS / 0 SKIP; exact cancellation SQL PostgreSQL: 1 PASS.
- Isolated CRUD Gateway stack: 26 PASS groups / 1 policy BLOCKED; includes one real-HTTP Flutter widget test.
- No source behavior changed in this runtime gate; full suites were not rerun for documentation and deployment only. Do not sum overlapping runs.

## Mobile and remaining blockers

Gateway remains http://127.0.0.1:8081. Current Flutter Main API defaults match that URL and tenant. ADB lists no connected device; physical-phone/USB path and actual CRUD screens are NOT RUN. No emulator was started.

Safe whole-order cancellation is limited to eligible unpaid Dine-in before Bar acceptance/preparation/printing/Claim and no conflicting promo/checkout/transfer. Discount rules are unchanged. Per-cup edit/cancel, occupied-session merge, split-group collection and no-charge closing remain awaiting approved contracts in TABLE_CRUD_REMAINING_CONTRACTS_FOR_APPROVAL.md.

Web FE has not been cloned/tested. Enabling cancellation guard intentionally rejects the old staff Dine-in cancellation path with the protocol-required conflict; clients must use the new workflow. No claim of actual Web client validation.

## Recovery policy

Keep guard-aware images, schema/audit and protected keys. To pause new work, disable cancellation/discount capture while retaining both guards and the recovery path for accepted operations. Do not start old images or erase receipts/history as automatic rollback. The old stopped containers are retained for inspection, not approval for blind restoration. No rollback ran.

Related: TABLE_CRUD_LOCAL_GATE_RESULT_20261123.md, TABLE_CRUD_E2E_EVIDENCE.json, TABLE_CRUD_VALIDATION_20261123.md.
