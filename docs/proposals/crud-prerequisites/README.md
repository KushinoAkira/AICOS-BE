# CRUD local prerequisite - reviewed package

## Local SQL gate checkpoint - 23 November 2026

The user separately approved the eight-file local SQL gate. **8/8 stages PASS**, with fresh protected backup, isolated restore drill, checksum and preflight checks before execution. Only Docker cluster **7703616372368646182**, databases **aicos_ordering / aicos_kitchen**, was changed. Six empty tables / 79 columns were added; all **23 original business tables / 208 rows** and raw metadata of all 25 original tables are unchanged. Four EF history markers were added. Effective ACL, PK/FK/CHECK/index verification PASS.

**Runtime remains OFF.** Only the existing PostgreSQL started; 14 other existing containers remain stopped with unchanged identity/image/start time. No API activation, real cancellation/discount/payment, credentials change, automatic rollback, Windows PostgreSQL change, commit/push or PR merge. SQL approval does not include the separate image/machine-key/feature/runtime gate. Before a later approved startup, set Apriori__BackgroundEnabled=false and retain MigrateOnStartup=false.

Latest isolated CRUD Gateway E2E: **26 PASS groups / 1 policy BLOCKED**, including one real-HTTP Flutter test; focused Backend regression **51 PASS / 0 SKIP** and exact cancellation SQL PostgreSQL **1 PASS**. Flutter full **752 PASS / 10 SKIP**, analyzer 0 issues. No physical-phone or actual Web FE proof.

See docs/TABLE_CRUD_LOCAL_GATE_RESULT_20261123.md, docs/TABLE_CRUD_E2E_EVIDENCE.json and docs/TABLE_CRUD_REMAINING_CONTRACTS_FOR_APPROVAL.md. Older deployment/schema observations below describe the pre-gate state.


Original proposal dated 23/11/2026. Later explicit user approval authorized only the eight-file local SQL gate now recorded above; this folder alone does not authorize execution or runtime activation.

## Why this exists

Merged main contains EF migration `20261113093202_OrderBasketsAssociationRules`, earlier than the locally applied SessionCheckout/transfer history. The current cancellation preflight explicitly requires it. Do not run all pending migrations or remove that guard.

This proposal exports exactly that existing EF Up migration, between `OrderingCupFulfillmentFoundation` and `OrderBasketsAssociationRules`, using the offline design factory (127.0.0.1:1). No old migration, snapshot, Order/Bill or Payment column was edited. It adds **3 Ordering tables / 34 columns**:

- `ordering.association_rules`: 18 columns, PK and two indexes.
- `ordering.order_baskets`: 10 columns, PK, nonnegative total CHECK and two indexes.
- `ordering.order_basket_items`: 6 columns, PK, positive-quantity/nonnegative-amount CHECK, two indexes and a same-service FK to baskets.

There is no cross-service FK and no copy/backfill of live business data. Together with already prepared discount/cancellation SQL, the deployment candidate adds **6 tables**: five owned by Ordering, one by Kitchen. Do not describe all six as new CRUD logic; three are the missing main prerequisite.

## Execution procedure (SQL completed; runtime still requires approval)

Steps 1-8 were completed under the explicit SQL approval; do not rerun applied SQL. Steps 9-10 remain separate runtime/test scopes. The historical procedure below records the required checks.

1. Confirm Docker container ID, cluster, database, schema/history, ownership and ACL. At last observation, local `aicos-main-postgres` and applications were already stopped (exit 0, not OOM); this task did not start them. Latest operational preflight is **NOT RUN** because PostgreSQL is stopped. Historical target was cluster `7703616372368646182`; do not reuse it without checking.
2. After approval, start only the existing PostgreSQL container, keep business writers stopped, make fresh coordinated Ordering/Kitchen backups outside Git and restore-check into disposable copies. Do not overwrite operating databases.
3. Set session `aicos.expected_cluster` from fresh verification. Use psql `-X -v ON_ERROR_STOP=1`, bounded lock/statement timeouts, secure local migration-role access. No credentials in Git/logs/command text.
4. Run `00_preflight.READ_ONLY.sql` on **aicos_ordering**. STOP on partial schema/history/type mismatch. Inspect PK/FK/CHECK/index output; matching names alone do not prove compatibility.
5. Only after approval: run `01_expand.PROPOSAL.sql` on aicos_ordering. Single transaction, exact target/cluster/foundation guard, idempotent migration-history checks. No business-row INSERT/UPDATE/DELETE; the INSERT is only the EF history marker.
6. Only after permission approval: run `02_grants.PROPOSAL.sql` on Ordering, then `03_verify.READ_ONLY.sql`. Existing ordering_svc only: SELECT/INSERT on the three tables; UPDATE only current derived rule fields. No DELETE/TRUNCATE, role creation, password, ownership or PUBLIC REVOKE. This does not repair inherited/owner privileges; stop and propose a separate fix if they are broader.
7. Continue the separately reviewed discount package: `../session-discount/00_preflight.READ_ONLY.sql` → approved `01_expand.PROPOSAL.sql` → approved `02_grants.PROPOSAL.sql` → `03_verify.READ_ONLY.sql`.
8. Rerun cancellation preflight on Ordering/Kitchen. Only then approve its `01_ordering_expand.PROPOSAL.sql`, `02_kitchen_expand.PROPOSAL.sql`, `03_ordering_grants.PROPOSAL.sql`, `04_kitchen_grants.PROPOSAL.sql`, each against its own service database. Ordering grants now explicitly include **SELECT on table_transfer_operations**: cancellation checks pending transfers even if capture is paused. No write permission on that journal is added.
9. Separate runtime gate: matching reviewed images; existing DB passwords/JWT unchanged; separate cancellation machine key outside Git; MigrateOnStartup=false; guard first on Ordering/Kitchen, then capture/dispatcher. Keep Apriori background analysis paused with `Apriori:BackgroundEnabled=false` during this CRUD rollout. The new option defaults true to preserve existing main behavior; its disabled path is unit tested to open no DB/AI scope.
10. Do not execute real-money, cancellation or discount mutations against business orders as a smoke test. Full write-flow proof belongs to the isolated stack; device/read-only runtime checks are separate.

## Backup / rollback / locks

Create a fresh consistent backup while affected writers are stopped, and restore-drill before any operational expansion. New empty-table indexes are small, but catalog/FK locks can conflict with writers; fail on lock timeout, do not retry DDL blindly. Stop at the first failed stage. Never continue from partial/unknown state by recreating tables.

`90_rollback_EMPTY_ONLY.PROPOSAL.sql` is destructive and **not automatically approved**. It additionally requires `aicos.crud_apriori_rollback_approved=true`, the verified database/cluster, all three tables present and ACCESS EXCLUSIVE locks. It refuses any row; no CASCADE is used. It drops only these new empty tables and their one history marker. After any use, preserve data/history and use a reviewed forward fix. Do not erase rows to force rollback. Discount/cancellation audits have their own independent nonempty rollback guards.

Adding Apriori tables permits existing main basket/event logic to work. SQL itself does not enable mining, call AI or backfill orders. Before restarting services, review background options and keep the mining pause as above; no automatic promotion or analytics activation is included in this proposal.

## Actual isolated tests

`node scripts/tests/session-billing-stack.mjs --crud` verified:
- Exact SHA-256 and unchanged EF-generated body; wrong database/cluster rejected.
- Exact proposal on `aicos_ordering` **inside scratch cluster 7711211212756230185**, not the operational container or Windows PostgreSQL.
- Idempotent replay, 34 columns, PK/FK/CHECK/index set, least privilege/forbidden updates and DELETE.
- Baseline backup/restore; explicitly gated empty rollback/reapply; negative input rejected; nonempty rollback refused; used data restored unchanged.
- Entire CRUD run: **26 PASS groups / 1 policy BLOCKED**, including real Flutter HTTP, Identity, Gateway, PostgreSQL and Redis. See `../../TABLE_CRUD_E2E_EVIDENCE.json`.
- Separate exact cancellation proposal PostgreSQL regression: **1 PASS** after journal SELECT was added.
- Focused .NET cancellation/discount/actor/worker regression: **51 PASS / 0 SKIP**. Background-disabled test is a unit guard with rejecting scope factory, not a database integration test.

During that isolated E2E run no operational table/role/credentials/image/feature was changed. The subsequent separately approved local SQL gate is recorded above. The labels/network/container/cluster guard runs before every scratch SQL call. Only that test run's containers/network were removed. No physical-phone or Web FE client verification is implied.
