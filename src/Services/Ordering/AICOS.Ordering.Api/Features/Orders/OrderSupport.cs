using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Messaging;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts;
using AICOS.Contracts.Events;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Orders;

/// <summary>Who may see or touch which order (BR-04 brand isolation, BR-05 branch scoping).</summary>
internal static class OrderAccess
{
    public static readonly string[] CounterRoles = [AicosRoles.BrandAdmin, AicosRoles.BranchManager, AicosRoles.Cashier];

    public static bool IsStaff(ICurrentUser user) =>
        user.IsInRole(AicosRoles.BrandAdmin) || user.IsInRole(AicosRoles.BranchManager) || user.IsInRole(AicosRoles.Cashier) || user.IsInRole(AicosRoles.Barista);

    /// <summary>
    /// 404 for an order of another brand, or (for a customer) one that is not theirs; 403 for an order of another branch of the brand (staff).
    /// </summary>
    public static async Task<Order> LoadAsync(OrderingDbContext db, ICurrentUser user, Guid id, CancellationToken ct, bool track = true)
    {
        var tenantId = TenantScope.Require(user);
        var query = db.Orders.Include(o => o.Items).ThenInclude(i => i.Options).AsSplitQuery().Where(o => o.Id == id && o.TenantId == tenantId);
        var order = await (track ? query : query.AsNoTracking()).FirstOrDefaultAsync(ct) ?? throw new NotFoundException("Order", id);
        Ensure(user, order);
        return order;
    }

    public static void Ensure(ICurrentUser user, Order order)
    {
        if (IsStaff(user))
        {
            BranchAccess.EnsureCanAccess(user, order.BranchId);
        }
        else if (user.IsInRole(AicosRoles.Guest))
        {
            // A table token (see QrOrderEndpoints.PaymentAccessAsync): its user id is the table session.
            if (order.TableSessionId is null || order.TableSessionId != user.UserId)
            {
                throw new NotFoundException("Order", order.Id);
            }
        }
        else if (order.CustomerId is null || order.CustomerId != user.UserId)
        {
            throw new NotFoundException("Order", order.Id);
        }
    }

    public static PaymentMethod MethodOf(string provider) => provider switch
    {
        "Cash" => PaymentMethod.Cash,
        "VietQR" => PaymentMethod.BankTransfer,
        _ => PaymentMethod.EWallet,
    };
}

/// <summary>Sends the order events. A failure to publish is logged and never fails the change that already happened.</summary>
public sealed class OrderEventPublisher(IEventBus bus, IOrderNotifier notifier, IMenuCatalogClient menu, ILogger<OrderEventPublisher> logger)
{
    /// <summary>The changes a member is told about with a stored notification; the others (created, preparing, delivered) only move the live screen.</summary>
    private static readonly HashSet<string> NotifiedKinds = ["Paid", "Ready", "Completed", "Cancelled", "NoShow", "Unfulfillable", "Remake"];

    /// <summary>
    /// A change of the order the customer should see: pushed live to the table screen and the member's screens, and, for the kinds above, sent to
    /// Customer Service which keeps it as a notification of the member. <paramref name="kind"/> is Created, Paid, Preparing, Ready, Remake, Delivered,
    /// Completed, Cancelled, NoShow or Unfulfillable.
    /// </summary>
    public async Task ChangedAsync(Order o, string kind, CancellationToken ct)
    {
        await notifier.OrderChangedAsync(o, kind, ct);
        if (o.CustomerId is { } customerId && NotifiedKinds.Contains(kind))
        {
            await SafeAsync(new OrderStatusChangedIntegrationEvent(
                o.TenantId, o.Id, o.OrderCode, o.BranchId, customerId, kind, kind == "Remake" ? $"Remake:{o.RemakeCount}" : kind, o.TableNumber, o.FinalAmount, DateTime.UtcNow), ct);
        }
    }

    public Task DeliveredAsync(Order order, CancellationToken ct) =>
        SafeAsync(new OrderDeliveredIntegrationEvent(order.TenantId, order.BranchId, order.Id,
            order.TableSessionId, order.DeliveredBy, order.DeliveredAtUtc!.Value), ct);

    public Task SessionClosedAsync(TableSession session, CancellationToken ct) => notifier.SessionClosedAsync(session, ct);

    /// <summary>The guests of a table asked for the bill: the counter hears about it through the Kitchen hub.</summary>
    public Task BillRequestedAsync(TableSession session, string method, CancellationToken ct) =>
        SafeAsync(new TableBillRequestedIntegrationEvent(session.TenantId, session.BranchId, session.Id, session.TableCode, method), ct);

    private static IReadOnlyList<OrderItemDto> Items(Order o) =>
        o.Items.Select(i => new OrderItemDto(i.ProductId, i.ProductName, i.UnitPrice, i.Quantity, BarNote(i))).ToList();

    /// <summary>The bar and the cup stickers read the note: the chosen options first, then the customer note.</summary>
    internal static string? BarNote(OrderItem i)
    {
        var text = string.Join(" | ", new[] { i.OptionsText, i.Note }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return text.Length == 0 ? null : text.Length <= 300 ? text : text[..300];
    }

    /// <summary>The menu category of each product, for the reports. A menu that cannot be reached leaves the categories empty; the order is never held back.</summary>
    private async Task<IReadOnlyList<OrderItemDto>> ItemsWithCategoryAsync(Order o, CancellationToken ct)
    {
        var items = Items(o);
        try
        {
            var products = await menu.GetSellableProductsAsync(o.BranchId, ct);
            return items.Select(i => products.TryGetValue(i.ProductId, out var p) && !string.IsNullOrWhiteSpace(p.Category) ? i with { Category = p.Category } : i).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Menu categories unavailable for order {OrderId}; reported without categories.", o.Id);
            return items;
        }
    }

    public async Task CreatedAsync(Order o, CancellationToken ct)
    {
        await SafeAsync(new OrderCreatedIntegrationEvent(
            o.TenantId, o.Id, o.OrderCode, o.BranchId, o.CashierId, o.CustomerId, o.TableId, o.TableNumber, o.Type.ToString(), o.FinalAmount, o.IsPaid, o.PickupSlotStartUtc, await ItemsWithCategoryAsync(o, ct), o.CreatedAtUtc,
            PayFirst: o.PayFirst, FulfillmentMode: o.FulfillmentMode, DiscountAmount: o.DiscountAmount, PromotionCode: o.PromotionCode), ct);
        await ChangedAsync(o, "Created", ct);
    }

    /// <summary>Sends the products of an existing order to Reporting only (see <see cref="OrderItemsBackfillIntegrationEvent"/>).</summary>
    public async Task ItemsBackfillAsync(Order o, CancellationToken ct) =>
        await SafeAsync(new OrderItemsBackfillIntegrationEvent(o.TenantId, o.Id, o.BranchId, await ItemsWithCategoryAsync(o, ct)), ct);

    public async Task CancelledAsync(Order o, bool wasPaid, CancellationToken ct)
    {
        await SafeAsync(new OrderCancelledIntegrationEvent(
            o.TenantId, o.Id, o.BranchId, o.TableId, o.CancelledReason ?? string.Empty, wasPaid, Items(o), o.CancelledAtUtc ?? DateTime.UtcNow,
            o.OrderCode, o.CustomerId, o.PromotionCode, o.FinalAmount, o.Status.ToString()), ct);
        await ChangedAsync(o, o.Status.ToString(), ct);          // Cancelled, NoShow or Unfulfillable
    }

    public async Task PaidAsync(Order o, CancellationToken ct)
    {
        await SafeAsync(new OrderPaidIntegrationEvent(
            o.TenantId, o.Id, o.OrderCode, o.BranchId, o.CustomerId, o.FinalAmount, o.PaidAtUtc ?? DateTime.UtcNow), ct);
        await ChangedAsync(o, "Paid", ct);
    }

    /// <summary>
    /// The money of one order that was paid through the session bill, announced the way a per-order payment announces it (Reporting counts revenue
    /// and the payment method from this event; the staff are told of an online payment). The bill has ONE payment for all its orders, so each order
    /// gets its own payment id derived from the bill's payment and the order: the same bill and order always give the same id, and the staff
    /// notification (one per payment id) then carries the amount of that order and not of the first order of the bill.
    /// </summary>
    public Task PaymentSucceededAsync(Order o, string method, Guid billPaymentId, DateTime paidAtUtc, CancellationToken ct) =>
        SafeAsync(new PaymentSucceededEvent(o.TenantId, o.BranchId, OrderPaymentId(billPaymentId, o.Id), o.Id, o.FinalAmount, method, paidAtUtc), ct);

    public static Guid OrderPaymentId(Guid billPaymentId, Guid orderId) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"aicos:bill-order-payment:v1:{billPaymentId}:{orderId}"))[..16]);

    /// <summary>
    /// A member paid online: asks Identity Service to mail the receipt to the member's account. Not for cash at the counter (the cashier hands the
    /// printed bill) nor for a walk-in without an account.
    /// </summary>
    public async Task ReceiptAsync(Order o, string paymentMethod, CancellationToken ct)
    {
        if (o.CustomerId is not { } customerId || string.Equals(paymentMethod, "Cash", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var lines = o.Items
            .Select(i => new ReceiptLineDto(i.ProductName, string.IsNullOrWhiteSpace(i.OptionsText) ? null : i.OptionsText, i.Note, i.Quantity, i.UnitPrice, i.TotalPrice))
            .ToList();
        await SafeAsync(new OrderReceiptRequestedIntegrationEvent(
            o.TenantId, o.BranchId, o.Id, o.OrderCode, customerId, o.Type.ToString(), o.TableNumber, paymentMethod, o.PaymentId, o.PaidAtUtc ?? DateTime.UtcNow,
            o.OriginalAmount, o.PromotionCode, o.DiscountAmount, o.FinalAmount, lines), ct);
    }

    public async Task CompletedAsync(Order o, CancellationToken ct)
    {
        await SafeAsync(new OrderCompletedIntegrationEvent(
            o.TenantId, o.Id, o.BranchId, o.TableId, o.FinalAmount, o.CompletedAtUtc ?? DateTime.UtcNow), ct);
        await ChangedAsync(o, "Completed", ct);
    }

    private async Task SafeAsync<TEvent>(TEvent @event, CancellationToken ct)
        where TEvent : IntegrationEvent
    {
        try
        {
            await bus.PublishAsync(@event, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not publish {Event}; the change itself was saved.", typeof(TEvent).Name);
        }
    }
}

/// <summary>Turns a report date into a UTC interval in the time zone of the shop (default Asia/Ho_Chi_Minh, <c>Ordering:TimeZone</c>).</summary>
public sealed class ShopTime(TimeProvider clock, IConfiguration configuration)
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(configuration["Ordering:TimeZone"] ?? "Asia/Ho_Chi_Minh");

    public DateTime UtcNow => clock.GetUtcNow().UtcDateTime;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(UtcNow, _zone));

    public DateTime ToUtc(DateOnly date, TimeOnly time) => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), _zone);

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _zone);

    public DateTime StartOfDayUtc(DateOnly date) => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), _zone);
}
