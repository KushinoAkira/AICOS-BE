using System.Text.Json;
using AICOS.Contracts.Billing;
using AICOS.Contracts.Serving;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.OrderCancellation;

public static class OrderCancellationRules
{
    public static string Snapshot(Order order)
    {
        var snapshot = OrderResponse.From(order);
        return JsonSerializer.Serialize(snapshot with { Items = snapshot.Items.OrderBy(x => x.Id)
            .Select(x => x with { Options = x.Options?.OrderBy(o => o.OptionId).ToArray() }).ToArray() });
    }
    public static string Fingerprint(Order order) => BillIdentity.Hash(Snapshot(order));
    public static string? Blocked(Order o) => o.FulfillmentMode != FulfillmentModes.WholeOrder ? "order.cup_cancellation_required"
        : o.Type != OrderType.DineIn || o.TableSessionId is null || o.TableId is null || o.PayFirst || string.IsNullOrWhiteSpace(o.TableNumber) ? "order.cancel_session_required"
        : o.PaymentStatus != PaymentStatus.Unpaid || o.IsVoided || o.DeliveredAtUtc != null
            || o.CompletedAtUtc != null || o.Status is not (OrderStatus.Pending or OrderStatus.Confirmed) || o.RemakeCount != 0
            ? "order.cancel_bar_review_required"
        : !string.IsNullOrWhiteSpace(o.PromotionCode) ? "order.cancel_promotion_review_required" : null;

    /// <summary>The note Kitchen holds for a line (the very text the order-created event carried).</summary>
    public static string? KitchenNote(OrderItem i) => OrderEventPublisher.BarNote(i);

    /// <summary>Stable reason code when the requested line reductions are not allowed, null when they are.</summary>
    public static string? LinesBlocked(Order order, IReadOnlyCollection<(Guid ItemId, int Quantity)> lines)
    {
        if (lines.Count == 0 || lines.Select(l => l.ItemId).Distinct().Count() != lines.Count) return "order.cancel_lines_invalid";
        foreach (var (itemId, quantity) in lines)
        {
            var item = order.Items.FirstOrDefault(i => i.Id == itemId);
            if (item is null || quantity <= 0 || quantity > item.Quantity) return "order.cancel_lines_invalid";
        }
        return order.Items.Sum(i => i.Quantity) - lines.Sum(l => l.Quantity) <= 0 ? "order.cancel_all_lines_use_order_cancel" : null;
    }

    /// <summary>
    /// A rejected operation normally stays the answer (the Bar has the ticket; do not keep asking). A line reduction rejected only
    /// because the ticket and the order disagreed about a line (<c>order.cancel_lines_stale</c>) proves nothing about the Bar,
    /// so it must not block a new request for the same order, line or whole.
    /// </summary>
    public static bool RejectionBlocks(OrderCancellationOperation? operation) =>
        operation is { State: "REJECTED" } && operation.ReasonCode != "order.cancel_lines_stale";

    public static Task<bool> PendingSession(OrderingDbContext db, Guid session, CancellationToken ct) =>
        db.CancellationGuardEnabled ? db.Cancellations.AnyAsync(x => x.SessionId == session && x.CompletedAtUtc == null, ct) : Task.FromResult(false);

    internal static Task<T> Locked<T>(OrderingDbContext db, Guid tenant, Guid order, Guid table, Func<Task<T>> action, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            if (tx is not null)
                foreach (var key in new[] { $"aicos:delivery:{tenant}:{order}", $"aicos:counter-table:{tenant}:{table}" })
                    await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
            var result = await action();
            if (tx is not null) await tx.CommitAsync(ct);
            return result;
        });
}
