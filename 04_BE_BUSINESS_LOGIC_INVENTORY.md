# 04 — Backend business logic inventory

## Service/domain capabilities and key rules

| Module | Implemented functions/business capabilities | Principal rules/state transitions |
|---|---|---|
| Gateway | YARP route config, BearerTokenValidationMiddleware, platform health aggregation, rate limit groups | Reject invalid/expired bearer at gateway; guest paths pass tokenless; rate limits differ by route group; service remains authorization source. |
| BuildingBlocks | TenantScope, BranchAccess/Directory, JwtTokenService, Password/security middleware, CommonRules, ProblemDetails, audit interceptor, cache/event bus/HTTP client resilience | Missing tenant denied; BrandAdmin explicit branch or all-branch filter; staff constrained to claim branch; errors normalized; audit fields stamped. |
| IdentityOrganization | Auth endpoints/token issuer, OTP/refresh sessions, lockout/password change, registration/Google, tenants/branches/users/subscriptions/plan limits/audit | Session refresh rotates tokens; OTP expiry/use; failed attempts lock account; tenant status and plan limits gate operations; brand users scoped to tenant. |
| MenuCatalog | Category/product/options CRUD, price and branch publication/availability, public menu | Tenant-scoped unique records; branch override; availability transitions; publish selected branch/product set and emit MenuChanged. |
| TableReservation | Area/table/floor layout, batch/copy, table state, QR generation/regeneration, public QR resolve | QR tokens random and rotation invalidates previous; tables scoped tenant/branch; session/table status rules. |
| Ordering | Counter, takeaway and QR orders, item options, quote/revalidation, shared cart/session/bill, cancellation/no-show/line cancellation, pickup, idempotency, feedback, Apriori baskets | Idempotency keys scoped; order state gates modifications; validate authoritative menu and tenant/branch; cancellation reserves kitchen coordination; pickup capacity is locked; payment/order events drive projections. |
| Payments | Payment domain, provider adapters, cash, checkout, PayOS/MoMo/ZaloPay/VietQR, webhooks, refunds, reconciliation, split/session bills | Pending→Succeeded/Failed/Expired/Cancelled→partial/full refund; provider confirmation can make late payment win; release only after provider confirms unpaid; refund approval/transfer workflow; webhook idempotency. |
| KitchenOperations | Ticket creation/admission/recovery, barista transitions, remake, sticker/print, SignalR, serving claims/cup ACL | Paid/eligible orders enter bar; expected status/remake version prevents stale writes; only allowed transitions; recovery/admission protocol reconciles lost events. |
| WorkforceScheduling | Employee, shifts, attendance review, absence, replacement, pay rules/calculator, payroll periods/adjustments/payout, cash closings, support requests | Approved completed hours count; replacement pay separate; overtime threshold; payroll locks/reopen constraints; attendance transitions and shift-overlap/week-hour limits; cash discrepancy requires note. |
| ReportingAnalytics | event-fed order fact projection, sales/order/payment/peak reports and exports | Derived reports from events/projections; freshness and event-loss limits apply. |
| CustomerEngagement | Customer profile/preferences, loyalty rules/transactions, vouchers, notifications | Points earn/redeem/reverse via events; min thresholds; voucher eligibility/expiry/status; customer ownership and tenant scoping. |
| AI FastAPI | src/Services/Ai routers/config/security, current audit docs list chat/attendance/forecast/summary placeholders (501) | Do not claim this API is complete. |
| ai-models | Python menu client/catalog isolation, guardrails, rules/apriori, RAG/chat/recommendations/feedback model | Pydantic/input processing and tenant catalog checks; fallback and model quality require Python unit/evaluation tests. |

## Cross-service side effects
REST calls: order→menu/table/customer/payment; payment→order/kitchen; identity directories used to validate branch/user/tenant. Redis Pub/Sub events feed kitchen, reporting, customer, workforce and other projections. This is at-most-once (documented architecture); delivery loss, duplicate and out-of-order handling are important integration/failure tests. BackgroundService workers process expiry, retries/reconciliation/admission, pickup release, print and bill/cancellation outboxes. Exact runtime enablement is configuration-dependent.

## Duplicate/overlap and traceable rules
Validation has shared CommonRules plus feature-specific Validate/EnsureValid methods; some business constraints also live in domain constructors/methods and DB unique/check constraints. Authoritative API+DB enforcement must remain aligned. Price/order calculation spans Ordering and Payments; payroll only in Workforce. Identity, event consumers and reporting projections duplicate snapshots intentionally; drift/replay behavior needs tests.
