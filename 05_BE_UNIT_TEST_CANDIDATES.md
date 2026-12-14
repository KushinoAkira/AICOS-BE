# 05 — Backend unit-test candidates

The following high-risk candidates are based on implementation, not only names. “Test status” distinguishes direct unit coverage from integration coverage. Dependencies/side effects are called out so the unit boundary can be designed before implementation.

## BE-UTC-01 — TenantScope.Require
- Module/class/signature: BuildingBlocks.Security.TenantScope.Require(ICurrentUser user): Guid
- Source: src/BuildingBlocks/AICOS.BuildingBlocks/Security/TenantScope.cs:9
- FR/NFR: FR-61; NFR-03/04
- Rule/preconditions: tenant business data requires tenant claim; SuperAdmin/no tenant is denied.
- Partitions/boundaries/abnormal: tenant present; null tenant; empty Guid if claim parser permits; null user is programmer error.
- Expected: return claim tenant; absent tenant throws ForbiddenException code tenant.required. No state changes.
- Mocks: none.
- Existing: no dedicated method unit test identified; endpoint integration may exercise it.
- Scenarios: claim from user; missing tenant; assert exception/status/code.

## BE-UTC-02 — BranchAccess.Resolve / ResolveFilter / EnsureCanAccess
- Signatures: Resolve(ICurrentUser user, Guid? requestedBranchId): Guid; ResolveFilter(ICurrentUser user, Guid? requestedBranchId): Guid?; EnsureCanAccess(ICurrentUser user, Guid branchId): void
- Source: src/BuildingBlocks/AICOS.BuildingBlocks/Security/BranchAccess.cs:16,36,40
- FR/NFR: FR-61; NFR-03/05
- Rule/preconditions: BrandAdmin can select branch; null selection means all branches only for list filter; other staff are pinned to token branch.
- Partitions/boundaries/abnormal: admin selected/omitted; staff requested own/null/other; no token branch; empty branch id.
- Expected/exceptions: return resolved scope; missing admin branch ValidationFailedException; no staff branch/foreign request ForbiddenException.
- Side effects: none.
- Mocks: fake ICurrentUser only.
- Existing: no direct unit test located. API tenant/branch integration coverage exists but is not this pure method.
- Scenarios: all role/selection combinations; assert failure classification and never broaden staff filter.

## BE-UTC-03 — CommonRules validators
- Signatures: Required(ValidationErrors errors,string field,string? value,string label,int maxLength):void; Phone(ValidationErrors errors,string field,string? value):void; Email(ValidationErrors errors,string field,string? value):void
- Source: src/BuildingBlocks/AICOS.BuildingBlocks/Validation/ValidationErrors.cs:37,66,88
- FR/NFR: FR-45; NFR-07
- Rule/preconditions: required strings nonblank/within limit; phone/email must match accepted formats.
- Partitions/boundaries/abnormal: null/empty/whitespace; maxLength-1/max/equal+1; leading/trailing spaces; malformed Unicode/phone/email.
- Expected: append field errors deterministically; caller raises ValidationFailedException. No external state.
- Mocks: none.
- Existing: callers covered in API tests; direct CommonRules coverage not confirmed.
- Scenarios: exact boundary and malformed inputs; error key/count/message stability.

## BE-UTC-04 — PasswordService.Verify
- Signature: Verify(User user,string password):(bool Verified,string? Rehashed)
- Source: src/Services/IdentityOrganization/AICOS.IdentityOrganization.Api/Infrastructure/Passwords.cs:16
- FR/NFR: FR-45; NFR-02/09
- Rule: Identity PBKDF2 hash verifies; outdated parameters request rehash; wrong password never verifies.
- Partitions: matching/wrong/empty password; valid old hash requiring rehash; corrupted hash.
- Expected: true/null or true/new hash or false/null; corrupted storage must fail safely.
- Side effects: none beyond CPU; caller persists requested hash.
- Mocks: none; deterministic random salt means assert verification rather than exact hash.
- Existing: AuthEndpointsTests exercises PasswordService; dedicated direct tests not found.
- Scenarios: correct/wrong, rehash case, malformed hash behavior, no plaintext persistence.

## BE-UTC-05 — QR checkout idempotency
- Signatures: RequestKey(HttpContext):string?; ValidateKey(string):void; StoredKey(Guid,string):string; EnsureSame(Order,QrCheckoutRequest):void
- Source: src/Services/Ordering/AICOS.Ordering.Api/Features/Qr/QrCheckoutIdempotency.cs:28,36,42,50
- FR/NFR: FR-46/57/65; NFR-08/20/21
- Rule: request key optional; if supplied 8–80 chars; persisted hash scoped to session; replay with changed note conflicts.
- Partitions/boundaries/abnormal: absent/blank; lengths 7/8/80/81; whitespace trimming; same key/session vs different session; normalized note same/different.
- Expected/exceptions: null or stored key; ValidationFailedException; ConflictException qr.request_key_conflict. No DB writes in pure methods.
- Mocks: DefaultHttpContext for header only.
- Existing: QrIdempotentCheckoutTests covers integration persistence/replay; direct unit coverage partial.
- Scenarios: key boundaries, stable deterministic scoping, cross-session separation, note mismatch, repeated same order.

## BE-UTC-06 — PayrollCalculator.Calculate
- Signature: Calculate(Employee employee,IReadOnlyList<ShiftAssignment> records,PayRule rules,Func<ShiftAssignment,bool> hasEnded,decimal adjustments=0):PayrollLine
- Source: src/Services/WorkforceScheduling/AICOS.WorkforceScheduling.Api/Features/Payroll/PayrollEndpoints.cs:63
- FR/NFR: FR-17/28; NFR-21/36
- Rule: only payable approved nonabsent worked records count; full-time day rate; part-time hourly; daily threshold overtime multiplier; replacement hours/rate; VND rounded away from zero; unreviewed ended shifts counted.
- Partitions/boundaries/abnormal: full/part-time; 0, threshold-1, exact, threshold+1; multiple same-day records; replacement; absent/unapproved/declined; negative adjustment; fractional VND; zero/invalid rates.
- Expected/exceptions: exact PayrollLine totals/rounding; null hasEnded/invalid rule behavior should be defined. No persistence.
- Mocks: hasEnded delegate only.
- Existing: WorkforcePayrollTests.cs contains direct scenarios; significant direct coverage.
- Scenarios: inspect missing rounding halves, duplicate same-day, negative adjustment, invalid OvertimeAfterHours.

## BE-UTC-07 — Payment.MarkSucceeded / MarkFailed / MarkExpired / Cancel
- Signatures: MarkSucceeded(string? providerReference,DateTime now):void; MarkFailed(string reason):void; MarkExpired():void; Cancel(string reason):void
- Source: src/Services/Payments/AICOS.Payments.Api/Domain/Payments.cs:154,173,179,185
- FR/NFR: FR-39/40/49/58/65; NFR-08/20/21
- Rule: paid-late flag is set when success arrives after expired/cancelled/failed; success clears failure, stamps time/provider ref; failure/expiry/cancel state updates.
- Partitions/boundaries/abnormal: pending/succeeded/failed/expired/cancelled initial; duplicate success; null/empty provider ref; same/earlier/later UTC time; empty reason.
- Expected/exceptions: state and fields exact; characterize repeated callbacks and terminal-state behavior. No external state here.
- Mocks: none.
- Existing: PaymentResponseBankQrTests and payment integration suites call domain method; not exhaustive transition matrix.
- Scenarios: success after each late state; duplicate callback idempotency; old reference retention; failure after success policy.

## BE-UTC-08 — KitchenTicketTransitions.UpdateAsync / RemakeAsync
- Signatures: UpdateAsync(Guid id,UpdateKitchenTicketStatusRequest request,KitchenOperationsDbContext db,ICurrentUser user,DateTime now,CancellationToken ct,IConfiguration? configuration=null):Task<(KitchenTicket Ticket,bool Changed)>; RemakeAsync(Guid id,string reason,KitchenOperationsDbContext db,ICurrentUser user,DateTime now,CancellationToken ct):Task<KitchenTicket>
- Source: src/Services/KitchenOperations/AICOS.KitchenOperations.Api/Features/KitchenTicketTransitions.cs:12,61
- FR/NFR: FR-33–36/65; NFR-21/22
- Rule: eligible paid ticket; role gate; recovery clear; optimistic expected status/remake count; valid transition; optional ready-only switch; accepted cup/serving record; save once.
- Partitions/boundaries/abnormal: status transitions; unpaid; wrong role; stale expected status/count; negative count; replay same status; recovery pending; whole-order requirement; missing ticket; empty remake reason.
- Expected/exceptions: changed false for idempotent same status; otherwise persisted result; Forbidden/BusinessRule/Validation/Conflict/NotFound exceptions.
- Side effects: DbContext save, barista operation and event side effects.
- Mocks: EF InMemory context, current user/config/TimeProvider or Barista operations seam; separate pure transition test desirable.
- Existing: KitchenTests, KitchenRemakeTests, KitchenAdmissionRecoveryTests integration; direct transition unit coverage not confirmed.
- Scenarios: table-driven role/status matrix, optimistic concurrency, recover-clear, duplicate status, cancellation authorization.

## BE-UTC-09 — RedemptionEndpoints.RedeemAsync
- Signature: private static async Task<PointsRedemptionResponse> RedeemAsync(CustomerEngagementDbContext db,LoyaltyRulesService rules,LoyaltyOptions options,Customer customer,RedeemPointsRequest r,TimeProvider clock,ICurrentUser user,IEventBus bus,ILoggerFactory loggers,CancellationToken ct)
- Source: src/Services/CustomerEngagement/AICOS.CustomerEngagement.Api/Features/Loyalty/RedemptionEndpoints.cs:62
- FR/NFR: FR-14/53/66; NFR-04/21/36
- Rule: points ≥ configured minimum and ≤ balance; voucher value=points×redeem value; transaction and audit event created in tenant context.
- Partitions/boundaries/abnormal: null/0/min-1/min/exact balance/balance+1; zero/large value; no rule; foreign customer.
- Expected/exceptions: response with balance and voucher; below minimum/insufficient points throws BR exception; DB transaction and event publish.
- Mocks: EF context, rules, TimeProvider, IEventBus/logger.
- Existing: LoyaltyRedemptionTests integration; pure formula/no direct unit suite confirmed.
- Scenarios: min/balance boundaries, rollback on save/event failure, tenant mismatch.

## BE-UTC-10 — Voucher redemption/validation
- Signatures: ValidateAsync(ValidateVoucherRequest r,CustomerEngagementDbContext db,ICurrentUser user,TimeProvider clock,CancellationToken ct):Task<VoucherQuoteResponse>; RedeemAsync(RedeemVoucherRequest r,CustomerEngagementDbContext db,ICurrentUser user,TimeProvider clock,IEventBus bus,ILoggerFactory loggers,CancellationToken ct):Task<VoucherQuoteResponse>. Source: src/Services/CustomerEngagement/AICOS.CustomerEngagement.Api/Features/Vouchers/VoucherEndpoints.cs:317,327.
- FR/NFR: FR-15/53/66; NFR-04/07/21
- Rule: tenant/customer/branch, dates, minimum order, status, campaign and one-claim uniqueness determine quote; redeem is atomic/idempotent.
- Inputs: exact cutoff expiry; amount min-1/min; wrong tenant/branch/customer; already redeemed/revoked; concurrent requests.
- Expected: quote/no discount or business error; no duplicate redemption; exception should preserve transaction rollback.
- Dependencies: EF, clock, tenant/user, event/audit.
- Existing: voucher coverage appears in CustomerTests/loyalty integrations; dedicated direct unit coverage not identified.
- Test: table-driven eligibility and concurrent redemption/integrity.

## BE-UTC-11 — Payment webhook receiver/provider signature
- Signatures: WebhookSignature.Compute(string secret,string eventId,string transactionRef,string status,decimal amount):string and Verify(string secret,string eventId,string transactionRef,string status,decimal amount,string? signature):bool; WebhookEndpoints.ReceiveAsync(string provider,WebhookRequest r,PaymentsDbContext db,PaymentProcessor processor,SecretProtector protector,IOptions<PaymentOptions> options,CancellationToken ct):Task<WebhookResponse>. Sources: Payments/Infrastructure/Gateways.cs:88,94; Payments/Features/Payments/WebhookEndpoints.cs:28.
- FR/NFR: FR-40/49/58/65; NFR-08/20/21
- Rule: verify provider signature before mutation; duplicate event must not settle twice; unknown/late events reconcile.
- Inputs: valid/tampered/missing signature; duplicate event ID; unknown transaction; amount/ref mismatch; out-of-order success/fail; late success.
- Expected: reject invalid signature; one state transition/outbox event; reconcile mismatch; never double-credit.
- Mocks: provider secret/options, clock, EF/event bus, HTTP provider client.
- Existing: provider-specific integration tests exist; signature helper unit coverage should be confirmed.
- Test: cryptographic vectors and replay/parallel callback matrix.

## BE-UTC-12 — OrderCancellationRules.LinesBlocked / Snapshot / Fingerprint
- Functions: Snapshot(Order):string; Fingerprint(Order):string; LinesBlocked(Order,IReadOnlyCollection<(Guid ItemId,int Quantity)>):string?
- Source: src/Services/Ordering/AICOS.Ordering.Api/Features/OrderCancellation/OrderCancellationRules.cs:14,20,32
- FR/NFR: FR-30/54/62/67; NFR-21
- Rule: line cancellation validates item ownership and available quantity; fingerprint binds current bill/session state for safe operation.
- Partitions: no lines, duplicate IDs, zero/negative/oversized quantities, item not in order, full/partial cancellation, changed session/bill.
- Expected/exceptions: deterministic block reason/fingerprint; mutation not performed here.
- Mocks: none.
- Existing: SafeOrderCancellationTests and LineCancellationTests integration; unit suite status unverified.
- Test: exact/over quantities, duplicate entries and fingerprint changes after mutation.

## BE-UTC-13 — OrderFulfillmentProjection.Apply
- Signature: Apply(FulfillmentSnapshot snapshot,DateTime verifiedAt):SnapshotOutcome
- Source: src/Services/Ordering/AICOS.Ordering.Api/Features/Fulfillment/OrderFulfillmentProjection.cs:28
- FR/NFR: FR-33/35/67/69; NFR-21/22
- Rule: apply verified fulfillment snapshot monotonically/idempotently; stale/duplicate versions cannot regress delivered state.
- Inputs: version equal/lower/higher; missing cups; tenant/order mismatch; duplicate snapshot.
- Expected: accepted/ignored/rejected outcome; state mutation only on valid forward progress.
- Mocks: none for pure projection; persistence handled separately.
- Existing: CupServingFoundation/Guard/Persistence tests; direct state table can be expanded.

## BE-UTC-14 — AprioriMiner.MineTenantAsync
- Signature: MineTenantAsync(Guid tenantId,Guid? branchId,CancellationToken ct):Task<AprioriMineResult>
- Source: src/Services/Ordering/AICOS.Ordering.Api/Features/Analytics/AprioriMiner.cs:20
- FR/NFR: FR-52/63; NFR-16/36
- Rule: tenant/branch paid baskets in lookback window form distinct product transactions; published/promoted association rules emit event.
- Inputs: empty baskets, duplicates, small supports, boundary lookback, branch null/foreign branch, client unavailable.
- Expected: stable counts; only tenant scope; no cross-tenant mining; cancellation honored.
- Side effects: DB backfill/upsert, AI client call, event publish.
- Mocks: DbContext, IAprioriClient, IEventBus, options, TimeProvider/logger.
- Existing: AprioriStartupGuard and ai-models test_apriori; direct Miner unit coverage not confirmed.
- Test: tenant separation, branch subset, dedupe, threshold, outage and cancellation.

## BE-UTC-15 — GlobalExceptionHandler / Error normalization
- Signature: TryHandleAsync(HttpContext httpContext,Exception exception,CancellationToken cancellationToken):ValueTask<bool>; private Build(AppException exception,int status,Dictionary<string,object?>? extensions=null):ProblemDetails. Source: src/BuildingBlocks/AICOS.BuildingBlocks/Http/GlobalExceptionHandler.cs:14,69.
- FR/NFR: cross-cutting; NFR-07/33/37
- Rule: map domain exceptions to RFC7807 with stable status/code; do not leak secrets/stack in production.
- Inputs: each AppException, validation errors, unknown exception, cancelled request, sensitive messages.
- Expected: expected status/title/detail/extensions; generic 500 in production; log without credentials/PII.
- Mocks: logger/environment.
- Existing: no direct test identified; test API clients may assert statuses.
- Test: exception matrix + redaction assertions.
