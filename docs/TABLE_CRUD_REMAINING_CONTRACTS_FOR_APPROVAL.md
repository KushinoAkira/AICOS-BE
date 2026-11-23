# Remaining Table CRUD contracts — for approval, not implemented

Date: 23/11/2026. This document makes the remaining decisions concrete; it does not enable them or approve a migration.

## Source constraints verified

- Kitchen CupTask currently has Preparation Pending/Brewing/Ready and Service Waiting/Available/Reserved/Carrying/Served/Review, with stable CupId, OrderItemId, TicketId, version and fence. There is **no cancelled-cup state**; Review is custody uncertainty, not cancellation.
- Ordering OrderFulfillmentProjection rejects changes to the original manifest hash and Total. A cancelled cup cannot simply be deleted or silently removed from that projection.
- Current SplitPlan is a draft allocation by OrderItemId/quantity. Its response deliberately has paymentAvailable=false and amountDue=null. It allocates gross subtotal, not authoritative net group debt.
- Existing whole-order cancellation excludes CupV1, accepted/prepared/claimed work, promo/voucher and paid/frozen sessions. Keep those protections.
- One session has one root Bill. Transferring obligations must preserve the original Order/Cup history and never make a cup payable twice.

## A. Per-cup cancellation before Bar — proposed next MVP

Eligibility: OPEN session, unpaid/unfrozen Bill, no pending Cash/QR/reconciliation/transfer, original cup still Pending+Waiting, no claim/acceptance/printing/preparation/remake/hold. Never release custody on timeout. Any accepted/carrying/served/review cup requires a separately approved Manager/Bar process.

Proposed public API in Ordering (additive, names provisional):
- GET /api/v1/orders/{id}/item-cancellations/eligibility: order/session/branch, eligible CupIds with versions, source fingerprint, reason codes.
- POST /api/v1/orders/{id}/item-cancellations: expectedSessionId, expectedFingerprint, cupIds/versions, reason, Idempotency-Key.
- GET operation + POST retry for the existing operation.

Kitchen owns reserve/commit/abort by CupId and its receipt, under existing order lock plus per-cup version/fence. Reserve blocks claim/start/print/serve. Ordering owns the immutable request and financial quantity projection; it applies only after Kitchen HELD evidence. ACK only after each service commits its local transaction. Outbox/inbox and reconciliation resume by operation ID; no distributed transaction.

Schema proposal: extend the cancellation operation payload with selected stable CupIds and before/after snapshots; add cup-level receipt uniqueness and a separate cancelled marker/revision. Do not remove cups or reuse Review. Ordering needs an explicitly versioned manifest-amendment contract plus cancelled/effective quantity so existing Total immutability remains meaningful. Reuse current audit/outbox infrastructure; exact migration follows an approved contract, not a speculative seven-table rewrite.

Bill quote excludes only proven cancelled units from effective debt, using original item-price/customization snapshots. The original Order/items remain historical. Existing manual discount becomes reviewRequired after cancellation; no automatic new percentage. Paid Bills/confirmed money remain immutable. All-cancelled sessions stay open until the separate no-charge close rule is approved.

Permissions: Cashier/Manager may request eligible pre-Bar cancellation; Barista cannot adjust prices/debt. Manager override after acceptance is not included. Mobile shows eligibility per cup, reason, confirmation and pending recovery; it never deletes a cup locally as success.

Acceptance: subset of identical drinks, stale version, Bar claim racing cancel, lost reserve/commit ACK, two Cashiers, crash/replay, cancelled cup cannot brew/claim/print/serve, root Bill/discount review consistent, CupV1 legacy guard and old Web callers remain protected.

## B. Edit an already submitted cup — decision required

Recommended audit-preserving approach: cancel an eligible original unit, then create an explicitly linked replacement with its own CupId and current approved price snapshot. Preserve original Order/Cup/sticker history; show the price difference before confirmation. Do not rewrite an accepted cup's product/options in place.

Needs explicit approval of replacement pricing (original vs current menu), whether replacement is a new round, failure handling between cancellation and creation, and Manager/Bar requirements after acceptance. Until those are agreed, only editing the unsent cart is allowed.

## C. Merge two occupied sessions — decision required

Two different meanings must not be confused:
1. Seating group only: link tables visually, retain each original session/root Bill. No money is moved; this is not a consolidated-Bill merge.
2. Full operational merge: explicitly choose the surviving session and move payment/serving obligations while retaining original Orders/CupIds/tickets. This needs Cup-level ownership/Quote-Freeze-PAID support from Item Transfer V2 and a durable merge journal.

Proposed safe first scope for option 2: same branch, both OPEN/unpaid/unfrozen; every transferred cup unprepared/unclaimed; no pending provider attempt, reconciliation, manual-discount review or unresolved transfer. No partial merge when any cup fails eligibility. Source session needs an explicit merged state/destination reference; its existing Bill cannot be marked PAID or discarded to pretend a transfer succeeded. The surviving Bill receives exactly the source reduction; conservation is verified from frozen snapshots. Need approval for the source Bill's new merged/voided status and close semantics before writing migrations.

Ordering orchestrates the operation, Kitchen reserves/reroutes custody and sticker destination snapshots, Payments owns debt movement/freeze, Table is a projection. Each service writes its own tables with durable ACK/reconciliation; timeout never releases reservations. Public legacy routes must reject bypasses.

Acceptance: both sources viewed as Bills already, stale session, simultaneous add/payment/claim/close, one-service crash, duplicate replay, source bill not collectible after ownership moved, exactly one payable owner per cup, no reset of prepared/served history.

## D. Collect split groups — financial policy approval required

Proposed minimum: one root Bill; stable cup allocation; distribute existing net discount/fees by deterministic whole-VND largest remainder, totals exactly equal the root snapshot. No per-group Bill entity created merely to collect. Group payment attempts link the root and frozen group revision; append-only events preserve Cash/QR evidence. Root becomes PAID only after all valid debt is covered once.

Recommended MVP choices requiring approval:
- First group collection freezes the whole Bill; no add/edit/reallocation afterward.
- At most one unresolved QR attempt per root at a time; query/verify before retry or Cash switch.
- Confirmed groups cannot be edited/reassigned; all remaining obligations must be assigned before beginning collection.
- Specify discount/fee rounding, failed/expired attempt recovery and remainder handling. Current promo/zero-total restrictions remain.

API design after approval: group quote/freeze, Cash/QR create/status and root settlement proof. Current split-plan GET/PUT/history stay backward compatible; paymentAvailable remains false until the new contract is deployed. No Mobile calculation can substitute for Backend financial proof.

## E. Close an entirely cancelled session — separate policy

Proposed explicit no-charge-close permit, requiring all cancellations COMPLETED, no active cups/custody, no payment attempt/confirmed funds/reconciliation, and a fresh session/Bill fingerprint under the existing add/close lock. Preserve a cancelled/no-charge Bill record and reason/actor. Never fabricate Payment=0, PAID or a normal paid proof.

Needs approved Bill/session terminal states and authorized role (Cashier vs Manager). Table closes only after Backend verifies the permit and services agree. Current paid-only closing remains intact.

## Implementation order after approval

1. Operational schema/ACL gate for already-tested whole-order cancellation and discount.
2. Separate runtime gate/read-only smoke/device validation.
3. Approve A's manifest amendment and schema; implement/test cup cancellation.
4. Approve B's replacement rule; implement without mutating originals.
5. Complete Item Transfer V2 ownership contract, then select C's merge meaning.
6. Approve D/E's financial/close policies; implement with their own migrations and isolated E2E.

No Payment/Bill behavior, operational migration, feature, deployment, commit/push or presumed approval is introduced by this design.
