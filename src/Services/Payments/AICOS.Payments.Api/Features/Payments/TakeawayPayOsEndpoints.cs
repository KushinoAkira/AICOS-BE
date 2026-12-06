using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Infrastructure;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.Payments.Api.Features.Payments;

public static class TakeawayPayOsEndpoints
{
    public static void MapTakeawayPayOs(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/staff/takeaway/{orderId:guid}/payos").RequireAuthorization(p => p.RequireRole(PaymentAccess.CounterRoles));
        group.MapGet("", ReadAsync);
        group.MapPost("", CreateAsync).AddEndpointFilter<Features.CashierShifts.CashActorFilter>();
        group.MapPost("/{paymentId:guid}/query", QueryAsync).AddEndpointFilter<Features.CashierShifts.CashActorFilter>();
        group.MapPost("/{paymentId:guid}/cancel", CancelAsync).AddEndpointFilter<Features.CashierShifts.CashActorFilter>();
    }
    private static async Task<object> ReadAsync(Guid orderId, Guid branchId, PaymentsDbContext db, ICurrentUser user,
        IOrderDirectory orders, SecretProtector protector, IOptions<PayOsOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var order = await TakeawaySandboxEndpoints.Scope(orderId, branchId, user, orders, ct);
        var tenant = TenantScope.Require(user);
        var rows = await db.Payments.AsNoTracking().Where(x => x.TenantId == tenant && x.OrderId == orderId).ToListAsync(ct);
        // A link staff cancelled (verified unpaid by payOS) is released: it no longer counts as the order's payOS obligation.
        var live = rows.Where(x => !x.IsReleased).ToList();
        var attempt = live.Count == 1 ? live[0] : null;
        var valid = attempt is not null && attempt.BranchId == branchId && attempt.Method == PaymentProvider.PayOsCode
            && attempt.Amount == order.FinalAmount && attempt.RefundedAmount == 0 && order.Status is not ("Cancelled" or "NoShow" or "Unfulfillable");
        var state = rows.Count == 0 ? "None" : live.Count == 0 ? "Released" : !valid ? "Unknown"
            : attempt!.IsPaid && attempt.PaidAtUtc != null && !attempt.RequiresReconciliation ? "Confirmed"
            : attempt.ProviderState == ProviderState.Failed ? "Failed" : "Pending";
        var available = await PayOsStaffPolicy.AvailableAsync(db, protector, options.Value, tenant, branchId, ct);
        var bankQr = valid && state == "Pending" && attempt!.ExpiresAtUtc > clock.GetUtcNow().UtcDateTime && !string.IsNullOrEmpty(attempt.BankQrPayload)
            ? attempt.BankQrPayload : null;
        return new { Version = 3, OrderId = orderId, BranchId = branchId, Amount = order.FinalAmount,
            ProviderCode = PaymentProvider.PayOsCode, ProviderIsTest = false, Available = available, State = state,
            // A QR the cashier cancelled does not count: another one can be made (for the same or a new amount) while nothing else holds the order.
            CanCreate = available && live.Count == 0 && order.PaymentStatus == "Unpaid" && order.Status is not ("Cancelled" or "NoShow" or "Unfulfillable" or "Completed"),
            Attempt = attempt is null ? null : PaymentResponse.From(attempt),
            // Legacy field, unchanged meaning: the checkout link. Old clients keep working exactly as before.
            QrPayload = valid && state == "Pending" && PayOs.IsCheckoutUrl(attempt!.CheckoutUrl) ? attempt.CheckoutUrl : null,
            // Additive: the verified bank QR a banking app scans. Only while this attempt is pending and not expired, never for a final one.
            BankQrPayload = bankQr, BankQrFormat = bankQr is null ? null : "VietQR-EMV" };
    }
    private static async Task<object> CreateAsync(Guid orderId, TakeawayQrRequest r, HttpContext http, PaymentsDbContext db,
        ICurrentUser user, IOrderDirectory orders, IBranchDirectory branches, SecretProtector protector, IOptions<PayOsOptions> options,
        PaymentProcessor processor, GatewayRegistry gateways, TimeProvider clock, CancellationToken ct)
    {
        var order = await TakeawaySandboxEndpoints.Scope(orderId, r.BranchId, user, orders, ct);
        if (!await PayOsStaffPolicy.AvailableAsync(db, protector, options.Value, TenantScope.Require(user), r.BranchId, ct))
            throw new DependencyUnavailableException("payos-staff-channel");
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length is < 16 or > 80 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            || r.Amount <= 0 || r.Amount > 100_000_000 || r.Amount != decimal.Truncate(r.Amount) || r.Amount != order.FinalAmount)
            throw new ValidationFailedException("payment", "Stable key and exact whole VND amount required.");
        await OnlinePaymentCreation.CreateAsync(new(orderId, r.BranchId, r.Amount, PaymentProvider.PayOsCode, "takeaway-payos:v1:AICOS"),
            PaymentProvider.PayOsCode, db, processor, gateways, protector, user, branches, orders, ct, singleAttempt: true);
        return await ReadAsync(orderId, r.BranchId, db, user, orders, protector, options, clock, ct);
    }
    /// <summary>
    /// Staff cancel the unpaid payOS QR so the customer can pay cash instead. Only when payOS itself confirms the link is cancelled with nothing
    /// paid; money that already arrived is recorded through the normal query path and the cancel is refused. Unclear answers change nothing.
    /// </summary>
    private static async Task<object> CancelAsync(Guid orderId, Guid paymentId, Guid branchId, PaymentsDbContext db, ICurrentUser user,
        IOrderDirectory orders, SecretProtector protector, IOptions<PayOsOptions> options, PaymentProcessor processor, GatewayRegistry gateways,
        PayOsGateway payos, TimeProvider clock, CancellationToken ct)
    {
        await TakeawaySandboxEndpoints.Scope(orderId, branchId, user, orders, ct);
        var tenant = TenantScope.Require(user);
        if (!PayOsStaffPolicy.MatchesChannel(options.Value, tenant)) throw new DependencyUnavailableException("payos-channel");
        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId && x.TenantId == tenant && x.OrderId == orderId
            && x.BranchId == branchId && x.Method == PaymentProvider.PayOsCode, ct) ?? throw new NotFoundException("Payment", paymentId);
        if (payment.IsReleased) return await ReadAsync(orderId, branchId, db, user, orders, protector, options, clock, ct);
        if (payment.IsPaid || payment.Status != PaymentStatus.Pending)
            throw new ConflictException("Only an unpaid pending payOS QR can be cancelled.", "payment.payos_not_cancellable");
        var outcome = await payos.CancelUnpaidAsync(payment.TransactionRef, payment.Amount, ct);
        if (outcome == PayOsCancelOutcome.Paid)
        {
            await PaymentEndpoints.QueryAsync(paymentId, db, processor, gateways, user, ct);   // record the money that arrived
            throw new ConflictException("payOS reports money for this QR; it was not cancelled.", "payment.payos_paid");
        }
        if (outcome != PayOsCancelOutcome.Cancelled)
            throw new ConflictException("payOS did not confirm the cancellation; the QR is kept.", "payment.payos_cancel_unconfirmed");
        await PaymentOrderLock.RunAsync(db, tenant, orderId, async () =>
        {
            db.ChangeTracker.Clear();
            var row = await db.Payments.SingleAsync(x => x.Id == paymentId && x.TenantId == tenant, ct);
            if (!row.IsPaid && row.Status == PaymentStatus.Pending)
            {
                row.ReleaseAfterVerifiedProviderCancel();
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct);
        return await ReadAsync(orderId, branchId, db, user, orders, protector, options, clock, ct);
    }
    private static async Task<object> QueryAsync(Guid orderId, Guid paymentId, Guid branchId, PaymentsDbContext db, ICurrentUser user,
        IOrderDirectory orders, SecretProtector protector, IOptions<PayOsOptions> options, PaymentProcessor processor, GatewayRegistry gateways, TimeProvider clock, CancellationToken ct)
    {
        await TakeawaySandboxEndpoints.Scope(orderId, branchId, user, orders, ct);
        if (!PayOsStaffPolicy.MatchesChannel(options.Value, TenantScope.Require(user))) throw new DependencyUnavailableException("payos-channel");
        if (!await db.Payments.AnyAsync(x => x.Id == paymentId && x.TenantId == TenantScope.Require(user) && x.OrderId == orderId
            && x.BranchId == branchId && x.Method == PaymentProvider.PayOsCode, ct)) throw new NotFoundException("Payment", paymentId);
        await PaymentEndpoints.QueryAsync(paymentId, db, processor, gateways, user, ct);
        return await ReadAsync(orderId, branchId, db, user, orders, protector, options, clock, ct);
    }
}
