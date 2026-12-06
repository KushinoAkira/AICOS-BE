using System.Data;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Orders;

public sealed record SetOrderDiscount(string? ExpectedFingerprint, long? ExpectedRevision, string? Mode, decimal? Value, string? Reason);

public sealed record OrderDiscountView(Guid OrderId, Guid BranchId, string OrderCode, string Fingerprint, long Revision,
    decimal Subtotal, decimal Discount, decimal Total, bool CanEdit, string? ReasonCode,
    Guid? OperationId, string? Mode, decimal? Value, bool Replay = false);

/// <summary>
/// The manual discount of a takeaway or counter order, the same kind a cashier gives a table (percent or whole VND, with a reason).
/// It can be set only while nothing was paid or asked of payOS for the order, because Payment takes the amount from the order.
/// </summary>
public static class OrderDiscountEndpoints
{
    public static void MapOrderDiscounts(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/{id:guid}/manual-discount")
            .WithTags("Order manual discounts").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles))
            .AddEndpointFilter(async (context, next) =>
            {
                var services = context.HttpContext.RequestServices;
                if (!Enabled(services.GetRequiredService<IConfiguration>())) return Results.StatusCode(503);
                await services.GetRequiredService<IDiscountActorVerifier>()
                    .EnsureAsync(services.GetRequiredService<ICurrentUser>(), context.HttpContext.RequestAborted);
                return await next(context);
            });
        group.MapGet("", ReadAsync);
        group.MapPut("", SetAsync);
    }

    /// <summary>Its own switch, or the table discount switch when that one is not set: the cashier gets one rule for both.</summary>
    private static bool Enabled(IConfiguration config) =>
        config.GetValue<bool?>("OrderDiscount:Enabled") ?? config.GetValue<bool>("SessionDiscount:Enabled");

    private static async Task<Order> Scope(Guid id, OrderingDbContext db, ICurrentUser user, bool track, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var query = db.Orders.Include(x => x.Items).ThenInclude(x => x.Options).Where(x => x.Id == id && x.TenantId == tenant);
        var order = await (track ? query : query.AsNoTracking()).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Order", id);
        BranchAccess.EnsureCanAccess(user, order.BranchId);
        return order;
    }

    private static Task<OrderDiscountEvent?> Latest(OrderingDbContext db, Order order, CancellationToken ct) =>
        db.OrderDiscountEvents.AsNoTracking().Where(x => x.OrderId == order.Id && x.TenantId == order.TenantId)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Changes with what the cashier saw (lines, prices, promotion, discount), so a quote read before an edit cannot be applied after it.
    /// The order's progress at the bar is not part of it (the drink may be made while the cashier talks to the customer); whether
    /// the order can still be discounted is checked on its own, under the lock.
    /// </summary>
    private static string Fingerprint(Order o) => BillIdentity.Hash(JsonSerializer.Serialize(new
    {
        o.Id, o.PromotionCode, o.DiscountAmount,
        Lines = o.Items.OrderBy(i => i.Id).Select(i => new { i.Id, i.ProductName, i.Quantity, i.UnitPrice, i.TotalPrice, i.OptionsText, i.Note }),
    }));

    /// <summary>The stable reason why the discount cannot be changed now, or null. Payment is judged apart, by <see cref="PaymentBlock"/>.</summary>
    private static string? OrderBlock(Order o, OrderDiscountEvent? latest)
    {
        if (o.Type != OrderType.Takeaway || o.TableSessionId is not null || o.PickupSlotStartUtc is not null) return "discount.not_supported";
        if (o.PaymentStatus != PaymentStatus.Unpaid || o.IsVoided || o.RefundedAmount > 0) return "discount.order_locked";
        if (!string.IsNullOrWhiteSpace(o.PromotionCode)) return "discount.promotion_exists";
        return o.DiscountAmount != (latest?.AfterAmount ?? 0) ? "discount.reconciliation" : null;
    }

    private static async Task<string?> PaymentBlock(IOrderPaymentProbe payments, Guid orderId, bool failClosed, CancellationToken ct)
    {
        try
        {
            return (await payments.ReadAsync(orderId, ct)).HoldsAmount ? "discount.payment_started" : null;
        }
        catch (DependencyUnavailableException) when (!failClosed)
        {
            // A read only shows that the answer is not known; a change never goes ahead on a guess.
            return "discount.payment_unknown";
        }
    }

    private static OrderDiscountView View(Order o, OrderDiscountEvent? latest, string? reason) =>
        new(o.Id, o.BranchId, o.OrderCode, Fingerprint(o), latest?.Revision ?? 0, o.OriginalAmount, o.DiscountAmount,
            o.FinalAmount, reason is null, reason, latest?.Id, latest?.Mode, latest?.Value);

    private static async Task<OrderDiscountView> ReadAsync(Guid id, OrderingDbContext db, ICurrentUser user,
        IOrderPaymentProbe payments, CancellationToken ct)
    {
        var order = await Scope(id, db, user, false, ct);
        var latest = await Latest(db, order, ct);
        var reason = OrderBlock(order, latest) ?? await PaymentBlock(payments, id, false, ct);
        return View(order, latest, reason);
    }

    private static async Task<OrderDiscountView> SetAsync(Guid id, SetOrderDiscount r, HttpContext http, OrderingDbContext db,
        ICurrentUser user, IOrderPaymentProbe payments, TimeProvider clock, CancellationToken ct)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString().Trim();
        var reason = r.Reason?.Trim();
        if (key.Length is < 8 or > 80 || r.ExpectedFingerprint is not { Length: 64 }
            || r.ExpectedFingerprint.Any(c => !Uri.IsHexDigit(c)) || r.ExpectedRevision is null or < 0
            || r.Mode is not ("AMOUNT" or "PERCENT") || r.Value is null or < 0 or > 9_999_999_999_999_999m
            || reason is null || reason.Length is < 5 or > 250)
            throw new ValidationFailedException("discount", "Valid quote, revision, mode, value, reason and request key required.");
        var before = await Scope(id, db, user, false, ct);
        var actor = user.UserId ?? throw new UnauthorizedException("Sign in first.");
        var operation = new Guid(Convert.FromHexString(BillIdentity.Hash($"order-discount:{before.TenantId}:{actor}:{key}"))[..16]);
        var hash = BillIdentity.Hash(JsonSerializer.Serialize(new { id, r.ExpectedFingerprint, r.ExpectedRevision, r.Mode, r.Value, Reason = reason }));
        // A repeat of a request that already went through answers from its receipt, even when the order has moved on since.
        var done = await db.OrderDiscountEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == operation, ct);
        if (done is null)
        {
            // Asked before the lock: Payment is another service, so it cannot be locked with the order. It also reads the amount from
            // the order when it takes money, and refuses a payment whose amount no longer matches.
            if (await PaymentBlock(payments, id, true, ct) is { } started) throw new ConflictException("Payment already depends on this order's amount.", started);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
            if (transaction is not null)
            {
                var orderLock = $"aicos:order-discount:{before.TenantId}:{id}";
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({orderLock}, 0))", ct);
            }

            var previous = await db.OrderDiscountEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == operation, ct);
            if (previous is not null)
            {
                if (previous.RequestHash != hash || previous.OrderId != id || previous.ActorId != actor || previous.TenantId != before.TenantId)
                    throw new ConflictException("Request key reused for different input.", "discount.key_conflict");
                return JsonSerializer.Deserialize<OrderDiscountView>(previous.ResultJson)! with { Replay = true };
            }

            var order = await Scope(id, db, user, true, ct);
            var latest = await Latest(db, order, ct);
            if (OrderBlock(order, latest) is { } blocked) throw new ConflictException("This discount cannot be changed.", blocked);
            if (Fingerprint(order) != r.ExpectedFingerprint || (latest?.Revision ?? 0) != r.ExpectedRevision)
                throw new ConflictException("Order or discount revision changed.", "discount.stale");
            var after = SessionDiscountCalculation.Allocate([order], r.Mode!, r.Value!.Value).Single().After;
            var old = order.DiscountAmount;
            order.SetManualDiscount(after);
            var revision = checked((latest?.Revision ?? 0) + 1);
            var result = View(order, null, null) with { Revision = revision, OperationId = operation, Mode = r.Mode, Value = r.Value };
            db.OrderDiscountEvents.Add(new OrderDiscountEvent
            {
                Id = operation, TenantId = order.TenantId, BranchId = order.BranchId, OrderId = id, ActorId = actor,
                Revision = revision, RequestHash = hash, Reason = reason, Mode = r.Mode!, Value = r.Value.Value,
                BeforeAmount = old, AfterAmount = after, ResultJson = JsonSerializer.Serialize(result),
                CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return result;
        });
    }
}
