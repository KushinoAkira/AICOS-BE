using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Contracts.Orders;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.OrderCancellation;

public sealed record LineCancellationLine(Guid ItemId, int Quantity);
public sealed record RequestLineCancellation(Guid? ExpectedSessionId, string? ExpectedFingerprint, LineCancellationLine[]? Lines, string? Reason);
public sealed record LineCancellationItemView(Guid ItemId, string ProductName, string? OptionsText, string? Note, int Quantity, int? OriginalQuantity, decimal UnitPrice);
public sealed record LineCancellationView(Guid OrderId, Guid BranchId, Guid? SessionId, string OrderCode, string OrderStatus, decimal Amount,
    string Fingerprint, bool CanRequest, string? ReasonCode, LineCancellationItemView[] Items, CancellationOperationView? Operation);

/// <summary>
/// Cancel part of an order (a line, or some units of a line) before the Bar accepts the ticket. It rides the same durable
/// reserve/apply/commit protocol, locks, audit snapshots and recovery as whole-order cancellation; the order stays alive.
/// Off by default (<c>OrderLineCancellation:Enabled</c>) and it also needs the whole-order cancellation guard.
/// </summary>
public static class LineCancellationEndpoints
{
    public static void MapLineCancellations(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/{orderId:guid}/line-cancellation").WithTags("Safe line cancellation")
            .RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles))
            .AddEndpointFilter(async (context, next) =>
            {
                var services = context.HttpContext.RequestServices; var config = services.GetRequiredService<IConfiguration>();
                if (!config.GetValue<bool>("OrderLineCancellation:Enabled") || !config.GetValue<bool>("OrderCancellation:Enabled")
                    || !OrderCancellationMachineAuth.GuardEnabled(config) || !BillingMachineAuth.Enabled(config))
                    return Results.StatusCode(503);
                // Re-read the current account: a role embedded in an older token is not enough to change a bill.
                await services.GetRequiredService<IDiscountActorVerifier>().EnsureAsync(services.GetRequiredService<ICurrentUser>(), context.HttpContext.RequestAborted);
                return await next(context);
            });
        group.MapGet("", GetAsync);
        group.MapPost("", RequestAsync);
        // Recovery of an existing operation (either scope) is the existing POST /{orderId}/cancellation/{operationId}/retry.
    }

    private static async Task<string?> BlockedAsync(Order order, OrderingDbContext db, CancellationToken ct)
    {
        if (await OrderCancellationEndpoints.Blocked(order, db, ct) is { } reason) return reason;
        return order.Items.Sum(i => i.Quantity) < 2 ? "order.cancel_all_lines_use_order_cancel" : null;
    }

    private static async Task<LineCancellationView> GetAsync(Guid orderId, OrderingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var order = await OrderAccess.LoadAsync(db, user, orderId, ct, track: false);
        var operation = await db.Cancellations.AsNoTracking().Where(x => x.OrderId == orderId && x.TenantId == order.TenantId)
            .OrderBy(x => x.CompletedAtUtc != null).ThenByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        var reason = operation is { CompletedAtUtc: null } ? "order.cancel_pending"
            : OrderCancellationRules.RejectionBlocks(operation) ? operation!.ReasonCode : await BlockedAsync(order, db, ct);
        var items = order.Items.OrderBy(i => i.Id).Select(i => new LineCancellationItemView(i.Id, i.ProductName,
            string.IsNullOrWhiteSpace(i.OptionsText) ? null : i.OptionsText, i.Note, i.Quantity, i.OriginalQuantity, i.UnitPrice)).ToArray();
        return new(order.Id, order.BranchId, order.TableSessionId, order.OrderCode, order.Status.ToString(), order.FinalAmount,
            OrderCancellationRules.Fingerprint(order), reason is null, reason, items,
            operation is null ? null : OrderCancellationEndpoints.View(operation));
    }

    private static async Task<IResult> RequestAsync(Guid orderId, RequestLineCancellation r, HttpContext http, OrderingDbContext db,
        ICurrentUser user, OrderCancellationDispatcher dispatcher, TimeProvider clock, CancellationToken ct)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString().Trim(); var reason = r.Reason?.Trim();
        if (r.ExpectedSessionId is null || r.ExpectedFingerprint is not { Length: 64 } || r.ExpectedFingerprint.Any(x => !Uri.IsHexDigit(x))
            || r.Lines is not { Length: > 0 and <= 50 } || reason is null || reason.Length is < 5 or > 250 || key.Length is < 8 or > 80)
            throw new ValidationFailedException("cancellation", "Verified session/fingerprint, 1-50 lines, 5-250 character reason and request key required.");
        var requested = r.Lines.OrderBy(l => l.ItemId).Select(l => (l.ItemId, l.Quantity)).ToArray();
        var hint = await OrderAccess.LoadAsync(db, user, orderId, ct, track: false);
        if (hint.TableId is null) throw new ConflictException("Use a verified staff table session.", "order.cancel_session_required");
        var actor = user.UserId ?? throw new UnauthorizedException("Sign in first.");
        var id = new Guid(Convert.FromHexString(BillIdentity.Hash($"order-line-cancel:{hint.TenantId}:{actor}:{key}"))[..16]);
        // Tuples serialize as empty objects, so hash the line contents explicitly: a changed quantity under the same key must conflict.
        var hash = BillIdentity.Hash(JsonSerializer.Serialize(new
        {
            orderId, r.ExpectedSessionId, r.ExpectedFingerprint, Reason = reason,
            Lines = requested.Select(l => new { l.ItemId, l.Quantity }).ToArray()
        }));
        await OrderCancellationRules.Locked(db, hint.TenantId, orderId, hint.TableId.Value, async () =>
        {
            if (db.Database.IsRelational())
            {
                var opLock = $"aicos:order-cancel-key:{id}";
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({opLock}, 0))", ct);
            }
            var existing = await db.Cancellations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (existing is not null)
            {
                if (existing.TenantId != hint.TenantId || existing.OrderId != orderId || existing.ActorId != actor || existing.RequestHash != hash)
                    throw new ConflictException("Request key differs.", "order.cancel_key_conflict");
                return true;
            }
            var order = await OrderAccess.LoadAsync(db, user, orderId, ct);
            if (await BlockedAsync(order, db, ct) is { } blocked) throw new ConflictException("Order cannot be reduced directly.", blocked);
            if (order.TableId != hint.TableId || order.TableSessionId != r.ExpectedSessionId || OrderCancellationRules.Fingerprint(order) != r.ExpectedFingerprint)
                throw new ConflictException("Order or session changed.", "order.cancel_stale");
            if (OrderCancellationRules.LinesBlocked(order, requested) is { } invalid) throw new ConflictException("These lines cannot be cancelled.", invalid);
            if (await db.Cancellations.AnyAsync(x => x.OrderId == orderId && x.TenantId == order.TenantId && x.CompletedAtUtc == null, ct))
                throw new ConflictException("Inspect the pending cancellation first.", "order.cancel_pending");
            var lines = requested.Select(l =>
            {
                var item = order.Items.First(i => i.Id == l.ItemId);
                return new CancelLine(item.Id, item.ProductId, OrderCancellationRules.KitchenNote(item), item.Quantity, l.Quantity);
            }).ToArray();
            var now = clock.GetUtcNow().UtcDateTime;
            db.Cancellations.Add(new() { Id = id, TenantId = order.TenantId, BranchId = order.BranchId, SessionId = r.ExpectedSessionId.Value,
                TableId = hint.TableId.Value, OrderId = order.Id, ActorId = actor, RequestHash = hash, Fingerprint = r.ExpectedFingerprint,
                OrderCode = order.OrderCode, TableCode = order.TableNumber!, Reason = reason, BeforeJson = OrderCancellationRules.Snapshot(order),
                Scope = "LINES", LinesJson = JsonSerializer.Serialize(lines), CreatedAtUtc = now, NextAttemptAtUtc = now });
            await db.SaveChangesAsync(ct); return true;
        }, ct);
        await dispatcher.TryAsync(id, ct);
        var result = await db.Cancellations.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        return Results.Json(OrderCancellationEndpoints.View(result), statusCode: result.CompletedAtUtc is null ? 202 : 200);
    }
}
