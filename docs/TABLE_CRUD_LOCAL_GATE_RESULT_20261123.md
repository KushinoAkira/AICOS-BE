# Table CRUD local SQL gate — 23/11/2026

User approved only this gate: start the existing PostgreSQL, keep apps stopped, verify cluster 7703616372368646182, fresh backup/restore drill, then the eight reviewed expand/GRANT files only after preflight PASS. No business-data deletion, credentials reset, automatic rollback, API activation or live transaction smoke. This is not approval for per-cup cancellation, occupied merge, group collection or no-charge closure.

- Expected container: aicos-main-postgres / c014190eed2dd5a00374c4a7e45678a7ca6bb7c897dea75c0c952d82eb3043d1.
- Affected databases: aicos_ordering and aicos_kitchen only. Windows PostgreSQL/aicos_db and every other service database are out of scope.
- Fresh backup/restore: PASS; protected manifest and isolated drill evidence below.
- Operational preflight: PASS before SQL; stage prerequisites verified sequentially.

| Stage | Database | SQL | Result |
| --- | --- | --- | --- |
| 1 | Ordering | crud-prerequisites/01_expand.PROPOSAL.sql | PASS (exit 0, verified) |
| 2 | Ordering | crud-prerequisites/02_grants.PROPOSAL.sql | PASS (exit 0, verified) |
| 3 | Ordering | session-discount/01_expand.PROPOSAL.sql | PASS (exit 0, verified) |
| 4 | Ordering | session-discount/02_grants.PROPOSAL.sql | PASS (exit 0, verified) |
| 5 | Ordering | order-cancellation/01_ordering_expand.PROPOSAL.sql | PASS (exit 0, verified) |
| 6 | Kitchen | order-cancellation/02_kitchen_expand.PROPOSAL.sql | PASS (exit 0, verified) |
| 7 | Ordering | order-cancellation/03_ordering_grants.PROPOSAL.sql | PASS (exit 0, verified) |
| 8 | Kitchen | order-cancellation/04_kitchen_grants.PROPOSAL.sql | PASS (exit 0, verified) |

Paths are under docs/proposals. Stop on any failure; no automatic rollback. Source/new runtime has not been deployed by this gate. The sequential execution log below records actual exits and the following verification for every stage; all eight are complete.

## Backup and final preflight PASS

Only PostgreSQL started. Exact approved container/cluster verified; no affected DB clients, all applications stopped. Protected backup manifest: C:\Users\ASUS\AppData\Local\AICOS\backups\table-crud-20261123-26bb4d2c05\manifest.json. DPAPI CurrentUser round-trip hashes PASS. Restore cluster 7711217432044699694, tmpfs/internal network/no host port, 25 table data counts/hashes matched. Sixteen PG varchar/text ANY/ALL literal-array deparser differences were narrowly compared; changed enum/operator/numeric logic self-checks reject mismatches. Initial null-array/metadata serialization/strict deparser guard attempts stopped before any operating schema write; corrected and rerun successfully. Restore used --no-owner --no-acl; operating ACL is verified separately. Scratch containers/network removed.

Eight SQL byte checksums PASS; no DROP/TRUNCATE/business UPDATE/DELETE in approved apply files. All original data/raw schema hashes still match fresh backup. Apriori/discount Ordering and cancellation Kitchen read-only preflights PASS. Cancellation Ordering preflight is deliberately deferred until the approved prerequisite/discount stages complete, not bypassed.

Stage 1 SQL exit 0: docs/proposals/crud-prerequisites/01_expand.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 1 verification PASS: 3 empty prerequisite tables / 34 columns, one Apriori history row; no backfill.

Stage 2 SQL exit 0: docs/proposals/crud-prerequisites/02_grants.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 2 verification PASS: 3 tables: SELECT/INSERT, derived rule UPDATE only; DELETE/TRUNCATE/basket UPDATE denied; 34 columns/6 constraints/9 indexes verified.

Stage 3 SQL exit 0: docs/proposals/session-discount/01_expand.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 3 verification PASS: manual discount audit: 13 columns, one history row, empty audit; existing order data not backfilled.

Stage 4 SQL exit 0: docs/proposals/session-discount/02_grants.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 4 verification PASS: append-only audit SELECT/INSERT; audit UPDATE/DELETE/TRUNCATE denied; existing order discount columns writable; verify SQL PASS.

Stage 5 SQL exit 0: docs/proposals/order-cancellation/01_ordering_expand.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 5 verification PASS: both cancellation preflights PASS after prerequisites; 22-column operation journal, one history row, empty.

Stage 6 SQL exit 0: docs/proposals/order-cancellation/02_kitchen_expand.PROPOSAL.sql on aicos_kitchen. Verification pending.

Stage 6 verification PASS: Kitchen receipt: 10 columns, nullable local ticket FK, one history row, empty; no ticket updates.

Stage 7 SQL exit 0: docs/proposals/order-cancellation/03_ordering_grants.PROPOSAL.sql on aicos_ordering. Verification pending.

Stage 7 verification PASS: Ordering operation SELECT/INSERT + workflow-column UPDATE; immutable hash/before snapshot UPDATE and DELETE/TRUNCATE denied; transfer journal SELECT allowed.

Stage 8 SQL exit 0: docs/proposals/order-cancellation/04_kitchen_grants.PROPOSAL.sql on aicos_kitchen. Verification pending.

Stage 8 verification PASS: Kitchen receipt SELECT/INSERT + state/reason/time UPDATE; immutable hash UPDATE and DELETE/TRUNCATE denied; no role/LOGIN/password/ownership change.

## Final result - PASS

All eight stages exited 0 and were verified sequentially. No stage was retried after an unknown commit; no operating SQL rollback was run. Exactly the reviewed SQL byte hashes were used and remain unchanged after execution.

| Scope | Before | After | Difference |
| --- | ---: | ---: | ---: |
| Ordering tables | 13 | 18 | +5 |
| Ordering columns | 167 | 236 | +69 |
| Kitchen tables | 12 | 13 | +1 |
| Kitchen columns | 161 | 171 | +10 |
| Total tables | 25 | 31 | +6 |
| Total columns | 328 | 407 | +79 |

Counts include each service EF history table. All six added tables are empty. New schema has 6 PK, 5 same-service FK, 5 CHECK and 21 valid indexes; no unvalidated constraint or cross-schema FK. New table owners are the migration/admin role, not service roles. Effective SELECT/INSERT/allowed-column UPDATE are present; DELETE/TRUNCATE and immutable audit-field updates were denied where checked. Service roles retain LOGIN and have no superuser/CREATEROLE/CREATEDB/BYPASSRLS; no password, LOGIN, ownership or PUBLIC privilege statement was executed.

All **23 original business tables / 208 rows** retain exact row counts and data MD5. All 25 original tables retain their raw column/default/constraint/index metadata hash. Original migration history rows are unchanged; only three Ordering rows (Apriori, manual discount, safe cancellation) and one Kitchen row (receipt) were inserted. No Bill, Payment, real Order, discount, Kitchen ticket, session state or customer data was changed by this gate.

Protected backup: `%LOCALAPPDATA%/AICOS/backups/table-crud-20261123-26bb4d2c05/manifest.json` with two `.dump.dpapi` files (112,848 raw bytes total). Keep this Windows profile/machine to decrypt DPAPI CurrentUser. Restore drill cluster `7711217432044699694` verified all 25 tables on an isolated internal/tmpfs/no-host-port container. The logical CHECK/index comparison allowed only the 16 observed equivalent varchar/text literal-array ANY/ALL cast rewrites that PostgreSQL emits on dump/restore; enum/operator/numeric changes are rejected by self-checks. Backup files/data hashes were not modified to make the drill pass. Restore `--no-owner --no-acl` deliberately does not claim to restore service-role security; effective local ACL was verified separately after GRANT. Scratch restore containers/networks were removed.

Only existing PostgreSQL was started. The other **14 preexisting application/old-image/Redis containers** retain IDs, images, start times and stopped state. Ordering/Kitchen/Payments `Database__MigrateOnStartup=false`. No API was started or called, no credentials/JWT were read/rotated for runtime, no callback/provider/tunnel/payment was enabled, no seed/backfill or automatic rollback. Windows PostgreSQL/aicos_db and every other operating service database remain outside this gate. No commit/push or PR merge.

## Remaining gate - NOT approved or executed

Local schema/ACL blockers for the existing safe whole-order cancellation and manual discount APIs are resolved. This does **not** activate the APIs on a phone. Next requires a separate runtime approval: build/review immutable Ordering/Kitchen/Payments images, preserve current credentials/JWT, provision a separate cancellation machine key securely, explicitly pause Apriori background mining, keep auto-migration OFF, enable guards before capture/dispatcher, start only approved dependencies and perform read-only smoke. No real order cancellation/discount/payment is permitted as an automatic smoke test.

Per-cup cancellation/editing, occupied-session merge, group collection and no-charge closing remain unimplemented pending the contracts in `TABLE_CRUD_REMAINING_CONTRACTS_FOR_APPROVAL.md`. SQL approval did not approve those policies.


## Subsequent separately approved runtime gate

After this SQL-only gate ended, the user separately approved runtime activation. See TABLE_CRUD_LOCAL_RUNTIME.md and TABLE_CRUD_LOCAL_RUNTIME_RESULT.json: 13 smoke groups PASS, local safe cancellation/discount APIs ON; no further SQL or business mutation. The remaining-gate section above is the historical SQL-gate stopping point.
