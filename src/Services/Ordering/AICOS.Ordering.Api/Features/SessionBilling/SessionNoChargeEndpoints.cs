using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.SessionBilling;

public sealed record NoChargeCloseView(Guid SessionId, Guid BranchId, string TableCode, bool Eligible, string[] Reasons);
public sealed record NoChargeCloseRequest(string? Reason);

/// <summary>
/// Closes a table session that never produced money: every round was cancelled through the safe cancellation flow and
/// Payments holds no Bill, attempt or payment. No Payment or Bill is created and nothing is marked PAID.
/// Off by default (<c>SessionNoChargeClose:Enabled</c>); any doubt (Payments unreachable, pending cancellation) refuses.
/// </summary>
public static class SessionNoChargeEndpoints
{
    public static void MapSessionNoCharge(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/qr/sessions/{id:guid}/no-charge-close")
            .WithTags("Session no-charge close").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles))
            .AddEndpointFilter(async (context, next) =>
            {
                var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                if (!config.GetValue<bool>("SessionNoChargeClose:Enabled") || !BillingMachineAuth.Enabled(config)
                    || !config.GetValue<bool>("OrderCancellation:Enabled") || !config.GetValue<bool>("OrderCancellation:GuardEnabled"))
                    return Results.StatusCode(503);
                var services = context.HttpContext.RequestServices;
                // Re-read the current account: a role embedded in an older token is not enough to close a table.
                await services.GetRequiredService<IDiscountActorVerifier>()
                    .EnsureAsync(services.GetRequiredService<ICurrentUser>(), context.HttpContext.RequestAborted);
                return await next(context);
            });
        group.MapGet("", ReadAsync);
        group.MapPost("", CloseAsync);
    }

    private static async Task<TableSession> ScopeAsync(Guid id, OrderingDbContext db, ICurrentUser user, bool track, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var query = track ? db.TableSessions : db.TableSessions.AsNoTracking();
        var session = await query.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant, ct) ?? throw new NotFoundException("Session", id);
        BranchAccess.EnsureCanAccess(user, session.BranchId);
        return session;
    }

    /// <summary>Empty when the session may be closed without charge; otherwise stable reason codes.</summary>
    internal static async Task<string[]> ReasonsAsync(OrderingDbContext db, IBillSettlementClient payments, TableSession session, CancellationToken ct)
    {
        var reasons = new List<string>();
        if (!session.IsOpen) reasons.Add("qr.session_closed");
        var orders = await db.Orders.AsNoTracking().Where(o => o.TableSessionId == session.Id).ToListAsync(ct);
        if (orders.Count == 0) reasons.Add("session.no_orders");
        if (orders.Any(o => !o.IsVoided)) reasons.Add("session.has_live_orders");
        if (orders.Any(o => o.IsVoided && o.Status != OrderStatus.Cancelled)) reasons.Add("session.not_cancelled");
        if (orders.Any(o => o.PaymentStatus != PaymentStatus.Unpaid || o.RefundedAmount > 0)) reasons.Add("session.money_touched");
        var cancelled = orders.Where(o => o.Status == OrderStatus.Cancelled).Select(o => o.Id).ToList();
        var verified = await db.Cancellations.AsNoTracking().Where(c => c.SessionId == session.Id && c.State == "COMPLETED")
            .Select(c => c.OrderId).ToListAsync(ct);
        if (cancelled.Except(verified).Any()) reasons.Add("session.cancellation_unverified");
        if (await Features.OrderCancellation.OrderCancellationRules.PendingSession(db, session.Id, ct)) reasons.Add("order.cancel_pending");
        if (await db.SessionCheckouts.AsNoTracking().AnyAsync(x => x.SessionId == session.Id, ct)) reasons.Add("billing.checkout_exists");
        if (reasons.Count == 0)
        {
            // Ask Payments last, only when every local check passed. No answer is a refusal.
            var answer = await payments.NoMoneyAsync(session.Id, new(session.TenantId, session.BranchId, [.. orders.Select(o => o.Id)]), ct);
            if (answer is null || answer.SessionId != session.Id) reasons.Add("payments.unavailable");
            else if (!answer.Clear) reasons.AddRange(answer.Reasons.Length > 0 ? answer.Reasons : ["billing.bill_exists"]);
        }
        return [.. reasons];
    }

    private static async Task<NoChargeCloseView> ReadAsync(Guid id, OrderingDbContext db, ICurrentUser user, IBillSettlementClient payments, CancellationToken ct)
    {
        var session = await ScopeAsync(id, db, user, false, ct);
        var reasons = await ReasonsAsync(db, payments, session, ct);
        return new(session.Id, session.BranchId, session.TableCode, reasons.Length == 0, reasons);
    }

    private static async Task<IResult> CloseAsync(Guid id, NoChargeCloseRequest request, OrderingDbContext db, ICurrentUser user,
        IBillSettlementClient payments, ShopTime clock, OrderEventPublisher events, ILoggerFactory logs, CancellationToken ct)
    {
        var reason = request.Reason?.Trim() ?? "";
        if (reason.Length is < 5 or > 250) throw new ValidationFailedException(nameof(request.Reason), "Reason must be 5 to 250 characters.");
        var session = await ScopeAsync(id, db, user, true, ct);
        var table = session.TableId;
        var closed = await TableSessionLock.RunAsync(db, session.TenantId, table, async () =>
        {
            if (db.Database.IsRelational()) await db.Entry(session).ReloadAsync(ct);
            if (!session.IsOpen) return false;
            if (session.TableId != table) throw new ConflictException("The session moved to another table. Reload before closing.", "qr.session_changed");
            var reasons = await ReasonsAsync(db, payments, session, ct);
            if (reasons.Length > 0) throw new ConflictException("This session cannot be closed without charge.", reasons[0]);
            session.Close(TableSessionCloseReason.Staff, clock.UtcNow);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
        if (closed)
        {
            await events.SessionClosedAsync(session, ct);
            logs.CreateLogger("SessionNoChargeClose").LogInformation(
                "Session {SessionId} (table {Table}) closed without charge by {ActorId}. Reason: {Reason}", session.Id, session.TableCode, user.UserId, reason);
        }
        return Results.NoContent();
    }
}
