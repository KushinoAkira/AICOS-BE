# Table CRUD validation — 23/11/2026

## Latest runtime checkpoint - 23 November 2026

After separate user approval, local cancellation/discount APIs are now ON. **13 runtime smoke groups PASS**; all 31 Ordering/Kitchen schema/data fingerprints match the pre-start SQL snapshot. DB credentials/JWT preserved; no new SQL or business mutation. See TABLE_CRUD_LOCAL_RUNTIME.md / TABLE_CRUD_LOCAL_RUNTIME_RESULT.json. Older OFF/pending statements below describe the earlier SQL-only gate. Device/authenticated business checks remain NOT RUN; blocked financial/Cup/merge policies are not activated.



## Local SQL gate checkpoint - 23 November 2026

The user separately approved the eight-file local SQL gate. **8/8 stages PASS**, with fresh protected backup, isolated restore drill, checksum and preflight checks before execution. Only Docker cluster **7703616372368646182**, databases **aicos_ordering / aicos_kitchen**, was changed. Six empty tables / 79 columns were added; all **23 original business tables / 208 rows** and raw metadata of all 25 original tables are unchanged. Four EF history markers were added. Effective ACL, PK/FK/CHECK/index verification PASS.

**Runtime remains OFF.** Only the existing PostgreSQL started; 14 other existing containers remain stopped with unchanged identity/image/start time. No API activation, real cancellation/discount/payment, credentials change, automatic rollback, Windows PostgreSQL change, commit/push or PR merge. SQL approval does not include the separate image/machine-key/feature/runtime gate. Before a later approved startup, set Apriori__BackgroundEnabled=false and retain MigrateOnStartup=false.

Latest isolated CRUD Gateway E2E: **26 PASS groups / 1 policy BLOCKED**, including one real-HTTP Flutter test; focused Backend regression **51 PASS / 0 SKIP** and exact cancellation SQL PostgreSQL **1 PASS**. Flutter full **752 PASS / 10 SKIP**, analyzer 0 issues. No physical-phone or actual Web FE proof.

See docs/TABLE_CRUD_LOCAL_GATE_RESULT_20261123.md, docs/TABLE_CRUD_E2E_EVIDENCE.json and docs/TABLE_CRUD_REMAINING_CONTRACTS_FOR_APPROVAL.md. Older deployment/schema observations below describe the pre-gate state.


Source worktree: `aicos-payment-main-integration-20261119`, branch `be/payment-main-integration-20261119`. Existing payOS WIP remains separate; no commit/push or merge PR #50.

## Implementation

Mobile now retains uncertain cancellation/discount requests across route reopening, scoped to tenant/actor/branch/session/order. A cancellation GET cannot prove which unknown POST key committed. A known operation survives a failed follow-up GET and is retried by its original ID. Unexpected operation/version/terminal-state responses fail closed. Assigned-branch checks run before requests. Shared navigation guard confirms discarding draft input or leaving an uncertain command; discount reload confirms discard and resets the form from Backend.

No new business endpoint, EF migration, financial policy, Ledger behavior or production secret was introduced in this task. Existing source for pre-Bar whole-order cancellation and manual discount is reused. No per-cup cancellation, occupied-session merge, split-group collection or zero-charge session close is silently activated.

## Backend test harness fixes

1. Windows checkout changed SQL line endings while the older table-transfer/split manifest included nonportable generated/mixed-line-ending hashes. Verified all eight canonical SQL bodies exactly against `git show HEAD:<path>` before writing. Added LF rules in `.gitattributes` and recalculated only the manifest over those same SQL statements. No EF migration or DDL body was changed. The initial guard failures were NOT PASS.
2. Offline `AICOS.Billing.StackTools scripts` Ordering baseline stopped at `OrderingCupFulfillmentFoundation`, omitting merged-main Apriori. `post.sql` begins after SessionCheckout and cannot restore a migration with an earlier ID. Moved the scratch-only baseline export target to `20261113093202_OrderBasketsAssociationRules`; kept full schema/type/nullability comparison rather than weakening assertions. No startup migration or live schema was run.

## Actual validation

| Suite | Result | Scope |
| --- | --- | --- |
| Flutter full regression | 752 PASS / 9 SKIP / 0 FAIL | Includes ten new CRUD safety tests; analyzer 0 issues |
| Backend Integration | 755 PASS / 69 SKIP / 0 FAIL | Database-gated tests skipped outside the dedicated runner |
| Identity | 210 PASS | Actual test project |
| BuildingBlocks | 15 PASS | Actual test project |
| Smoke | 50 PASS | InMemory HTTP smoke, not real DB E2E |
| Backend total across four projects | 1,030 PASS / 69 SKIP / 0 FAIL | Initial no-restore attempt had missing-assets errors for three projects; restored and tested each, retained successful Integration result |
| Isolated PostgreSQL runner | 25 PASS / 0 SKIP / 0 FAIL | Discount 6; cancellation 6; exact proposal SQL/ACL/repeat/empty rollback 1; other Bill/projection/QR regressions 12 |
| Gateway operations E2E | 44 groups PASS / 2 BLOCKED, exit 0 | Real PostgreSQL/Redis/Identity/Gateway and role logins; transfer/split draft workflow; not physical-phone or cancellation/discount E2E |

PostgreSQL scratch: cluster `7711065178352738339`, database `aicos_billflow_test`, random loopback port `58879`, private network/tmpfs/test credentials. HTTP TestServer uses explicit Identity/JWT/transport doubles, not the full-stack proof. Guarded runner removed only its own scratch container/network afterward. QR regression providers are doubles/Mock, never bank verification.

Both cancellation/discount proposal SQL + EF manifests: **19 entries PASS** with canonical UTF-8/LF; unchanged by this task.

## Operational local checks — READ ONLY

Verified `aicos-main-postgres`, cluster `7703616372368646182`. Current main architecture uses service databases, not the retired shared `aicos_db.public` design. Existing Ordering DurableTableTransfer and Kitchen routing histories exist. These tables do not yet exist:

- `aicos_ordering`: `ordering.session_discount_events` and `ordering.order_cancellation_operations`.
- `aicos_kitchen`: `kitchen.order_cancellation_receipts`.

Apriori `20261113093202_OrderBasketsAssociationRules` has no Ordering history entry. Do not infer object shape from missing history or apply it blindly. Review it separately before the cancellation proposal baseline gate. Exact preflight results: discount Ordering PASS, cancellation Kitchen PASS, cancellation Ordering exit 3 / missing manual-discount prerequisite. Apriori is an additional known prerequisite after that. All were executed as READ ONLY SQL; only connection-local cluster settings were supplied. Ordering/Kitchen/Payments MigrateOnStartup remains false. No operational CREATE/ALTER/GRANT or mutation API was executed.

## Approval boundary

Before local activation: separately review Apriori baseline; coordinate writer pause, fresh backup and restore drill; rerun exact cluster/history/schema preflight; separately approve manual-discount expansion/grants, Ordering cancellation expansion/grants, Kitchen receipt expansion/grants; verify ownership/inherited ACL; then separately approve matching images, machine key and guard-before-capture activation. Keep MigrateOnStartup false. Do not roll back or erase nonempty audit/receipts. No operations against Windows PostgreSQL or `aicos_db`.

Occupied-session merge still needs explicit Session/Bill/custody ownership. Per-item/Cup cancellation needs reserve/compensation/audit rules; split-group payment needs approved financial allocation. Cancelling every order does not authorize fake zero payments or PAID status. These remain BLOCKED.

## Reviewed transfer/split checksum changes

SQL statements match committed HEAD after canonical newline normalization; old and new hashes below are recorded for review.

| File | Previous manifest SHA-256 | Canonical LF SHA-256 |
| --- | --- | --- |
| 00_preflight.READ_ONLY.sql | 23da8d52db12fe67d090f6fc0e6b1895eba92cf3e7de900d98548b8f5f1dfa9e | 23da8d52db12fe67d090f6fc0e6b1895eba92cf3e7de900d98548b8f5f1dfa9e |
| 01_ordering_expand.sql | b83d37c53a587dd144030097abd52ebd422ca86f7dd376a0db054ca6c6844684 | 61f2864a3d9c9af6ce0c51148287beea29b906dd19b5b74be61ac2701bb29197 |
| 02_kitchen_expand.sql | ef4e38f46179b1897cb3a1da864f083c2eede11c7d18f0db6d17d35d0676e0e8 | 8786a310321831dcbeb1e33470c354d6d823d3eed430296ebb08e1c71931fdc0 |
| 03_payments_expand.sql | 97c23190186b9a35fa65e95802d2cc7056967e20be6893d29020d0c0b3633e01 | 948f7f484c22afae3a83a4b6d99f2aa79d1821cd00e3d3b9bdfcd0ff4b4c6e1b |
| 04_grants.PROPOSAL.sql | aa8df8b4e40854181dadea8a1ae9bedb2fc72ca23b285f6d348bb8b5a456d9ad | aa8df8b4e40854181dadea8a1ae9bedb2fc72ca23b285f6d348bb8b5a456d9ad |
| 90_ordering_rollback.EMPTY_ONLY.sql | b24d1a6d9aafe6dc0099dcec973f3a71ebbeaa460aad5924679120cbb619c230 | 479368a5427a142201f5df318bb42952468304cd4be3d5e6cabde81a6707cf28 |
| 91_kitchen_rollback.UNUSED_ONLY.sql | 378f5a53f6dbd408ee5a4352676417ff5bc1c97e2769ce78c9ffbe2f49ce2f40 | f9c24799677e3e16aadf3e6179c76aa5b0998c95214e782cf6092dcea0ae1cea |
| 92_payments_rollback.EMPTY_ONLY.sql | 0fb8cb9606e97b83da7fa445846abb87aa8b5ea6e5c62e680a20f635bebdda40 | 79f994f7157ae9ff8891f091ac15d7c9055ea085a1a6f681b5d16d5561479963 |

## Final Gateway evidence

Runner: node scripts/tests/session-billing-stack.mjs --operations. Test cluster 7711069510606344233; no host PostgreSQL port, tmpfs/private network/test credentials. Evidence: docs/TABLE_TRANSFER_SPLIT_E2E_EVIDENCE.json. Real Flutter HTTP login/repositories/Bill-screen integration is included, not a physical device test.

44 PASS groups include transfer during Kitchen outage, durable restart/ACK recovery, original Bill identity, source/target/actor history, Barista RBAC, two Staff racing one session (one winner/one 409), draft allocation/merge/delete-loss guard/replay, ledger/outbox/Reporting regression and guarded backup/restore/rollback. No split-group collection was performed.

Two BLOCKED runner groups remain explicit: gross/net sales/refund/Manager allocation policy, and Item Transfer/CupV1 routing/group-payment policy. QR is Mock only. Preexisting container IDs/images/start times/status/restart counts unchanged=true. Runner removed only its own containers/network; no operational volume touched. Earlier checksum and schema assertion failures were fixed before this successful run, not reported as PASS.
