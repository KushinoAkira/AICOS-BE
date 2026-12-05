using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

public sealed record ScanQrRequest(string? QrToken);

public sealed record ScanQrResponse(
    string SessionToken, Guid SessionId, Guid TenantId, Guid BranchId, Guid TableId, string TableCode, string AreaName, DateTime OpenedAtUtc);

public sealed record AddQrCartItemRequest(Guid? ProductId, int? Quantity, string? Note, List<Guid>? OptionIds);

public sealed record SetQrCartQuantityRequest(int? Quantity);

/// <summary><c>CartVersion</c> (optional) is the <c>version</c> of the cart the phone reviewed; when the cart changed since, nothing is ordered (409 <c>qr.cart_changed</c>).</summary>
public sealed record QrCheckoutRequest(string? Note, string? PromotionCode = null, string? CartVersion = null);

/// <summary>Sets the quantity of one choice to an absolute value (0 removes it), so a repeated request leaves the same cart.</summary>
public sealed record UpsertQrCartItemRequest(Guid? ProductId, int? Quantity, string? Note, List<Guid>? OptionIds);

/// <summary>The guests ask staff to come for the bill. <c>Method</c> is Cash or Transfer.</summary>
public sealed record QrBillRequest(string? Method);

/// <summary>A short-lived token that lets the people at this table pay the orders of this table online, and nothing else.</summary>
public sealed record QrPaymentAccessResponse(string AccessToken, DateTime ExpiresAtUtc, Guid BranchId);

public sealed record QrOrderStatus(Guid Id, string OrderCode, OrderStatus Status, PaymentStatus PaymentStatus, int ItemCount, decimal FinalAmount, DateTime CreatedAtUtc, DateTime? ReadyAtUtc, DateTime? DeliveredAtUtc);

public sealed record QrBillOrder(
    Guid OrderId, string OrderCode, OrderStatus Status, PaymentStatus PaymentStatus, DateTime CreatedAtUtc, decimal FinalAmount, IReadOnlyList<OrderItemResponse> Items,
    Guid? CashierId = null, Guid? CustomerId = null, DateTime? ReadyAtUtc = null, DateTime? DeliveredAtUtc = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool CancellationPending = false,
    decimal DiscountAmount = 0, string? PromotionCode = null);

/// <summary>The bill of the table: every round of the session. Cancelled orders are listed but not counted; <c>Due</c> is what is still unpaid.</summary>
public sealed record QrBillResponse(
    Guid SessionId, string TableCode, TableSessionStatus Status, IReadOnlyList<QrBillOrder> Orders, decimal Total, decimal Paid, decimal Due, bool CheckoutLocked = false)
{
    public static QrBillResponse From(TableSession session, IReadOnlyList<Order> orders)
    {
        var live = orders.Where(o => !o.IsVoided).ToList();
        var total = live.Sum(o => o.FinalAmount);
        var paid = live.Where(o => o.IsPaid).Sum(o => o.FinalAmount);
        return new QrBillResponse(
            session.Id, session.TableCode, session.Status,
            orders.OrderBy(o => o.CreatedAtUtc).Select(o => new QrBillOrder(
                o.Id, o.OrderCode, o.Status, o.PaymentStatus, o.CreatedAtUtc, o.FinalAmount, o.Items.Select(OrderItemResponse.From).ToList(),
                o.CashierId, o.CustomerId, o.ReadyAtUtc, o.DeliveredAtUtc, DiscountAmount: o.DiscountAmount, PromotionCode: o.PromotionCode)).ToList(),
            total, paid, total - paid);
    }
}

public sealed record TableSessionSummary(
    Guid Id, Guid BranchId, Guid TableId, string TableCode, TableSessionStatus Status, DateTime OpenedAtUtc, DateTime LastActivityAtUtc, int Orders, decimal Due,
    DateTime? BillRequestedAtUtc, string? BillRequestedMethod);

/// <summary>
/// Ordering from the table QR code, without an account (UC-49, FR-14). Routes: /api/v1/orders/qr. Everyone who scans the code of a table joins one
/// session and shares one cart (kept in Redis) and one bill. The guest identifies the session with the <c>X-Table-Session</c> header, a token that
/// only a scan of the real code returns. The price always comes from the Menu service. The guests ask staff for the bill (cash or transfer), or pay
/// online themselves with a short-lived token that is limited to the orders of this table.
/// A member who signs in (Customer token) earns points: the order is linked to them.
/// </summary>
public static class QrOrderEndpoints
{
    public const string SessionHeader = "X-Table-Session";

    public static void MapQrOrderEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/qr").WithTags("Table QR ordering");

        group.MapGet("/capabilities", CapabilitiesAsync).AllowAnonymous();
        group.MapPost("/scan", ScanAsync).AllowAnonymous();
        group.MapGet("/cart", GetCartAsync).AllowAnonymous();
        group.MapPost("/cart/items", AddItemAsync).AllowAnonymous();
        group.MapPut("/cart/items", UpsertItemAsync).AllowAnonymous();
        group.MapPut("/cart/items/{lineId:guid}", SetQuantityAsync).AllowAnonymous();
        group.MapDelete("/cart/items/{lineId:guid}", RemoveItemAsync).AllowAnonymous();
        group.MapDelete("/cart", ClearCartAsync).AllowAnonymous();
        group.MapPost("/checkout", CheckoutAsync).AllowAnonymous();
        group.MapGet("/orders", OrdersAsync).AllowAnonymous();
        group.MapGet("/orders/by-key/{key}", OrderByKeyAsync).AllowAnonymous();
        group.MapGet("/session/bill", BillAsync).AllowAnonymous();
        group.MapPost("/session/bill-request", RequestBillAsync).AllowAnonymous();
        group.MapPost("/session/payment-access", PaymentAccessAsync).AllowAnonymous();

        group.MapGet("/sessions", ListSessionsAsync).RequireAuthorization(AicosPolicies.Staff);
        group.MapGet("/sessions/{id:guid}/bill", StaffBillAsync).RequireAuthorization(AicosPolicies.Staff);
        group.MapGet("/sessions/{id:guid}/close-eligibility", CloseEligibilityAsync).RequireAuthorization(AicosPolicies.Staff);
        group.MapPost("/sessions/{id:guid}/close", CloseSessionAsync).RequireAuthorization(b => b.RequireRole(OrderAccess.CounterRoles));
    }

    // ------------------------------------------------------------------ the session
    private static async Task<TableSession> SessionAsync(
        HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, bool mustBeOpen, CancellationToken ct)
    {
        if (!tokens.TryRead(http.Request.Headers[SessionHeader].FirstOrDefault(), out var id, out var guestId))
        {
            throw new UnauthorizedException($"Scan the table QR code first (send the {SessionHeader} header).", "qr.session_invalid");
        }

        var session = await db.TableSessions.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new UnauthorizedException("This table session does not exist. Please scan the QR code again.", "qr.session_invalid");
        if (mustBeOpen && !session.IsOpen)
        {
            throw new ConflictException("This table session is closed. Please scan the QR code again to order more.", "qr.session_closed");
        }

        http.Items[GuestItem] = guestId;
        return session;
    }

    // ------------------------------------------------------------------ who is looking: each person at the table sees only their own
    private const string GuestItem = "qr.guest";

    /// <summary>
    /// Who is calling from the table: a signed-in member of this brand (their orders are linked to them), or one guest phone (the guest id in its
    /// table token). Both null only for a whole-table token from before guest phones existed: that caller still sees the whole table.
    /// </summary>
    private sealed record QrViewer(Guid? MemberId, Guid? GuestId)
    {
        public bool WholeTable => MemberId is null && GuestId is null;
    }

    private static QrViewer ViewerOf(HttpContext http, TableSession session)
    {
        var user = http.RequestServices.GetRequiredService<ICurrentUser>();
        if (user.IsInRole(AicosRoles.Customer) && user.TenantId == session.TenantId && user.UserId is { } member)
        {
            return new QrViewer(member, null);
        }

        return new QrViewer(null, http.Items.TryGetValue(GuestItem, out var g) ? g as Guid? : null);
    }

    /// <summary>The cart of the caller: every member and every guest phone at the table has a cart of their own.</summary>
    private static Guid CartOf(HttpContext http, TableSession session)
    {
        var viewer = ViewerOf(http, session);
        return QrCartStore.CartId(session.Id, viewer.MemberId, viewer.GuestId);
    }

    /// <summary>The orders of the session the caller may see: a member their own, a guest phone the ones it placed; staff use their own routes.</summary>
    private static IQueryable<Order> VisibleOrders(IQueryable<Order> orders, QrViewer viewer) =>
        viewer.MemberId is { } member ? orders.Where(o => o.CustomerId == member)
        : viewer.GuestId is { } guest ? orders.Where(o => o.GuestOwnerId == guest && o.CustomerId == null)
        : orders;

    /// <summary>
    /// A guest at the table has orders nobody has paid for yet. Nobody knows who that guest is, so only that same guest phone may scan or order on
    /// the table until the cashier has taken the money; any other phone, a signed-in member included, is turned away. Rounds the cashier rang up
    /// for the table are the cashier's to collect and do not count.
    /// </summary>
    private static async Task EnsureNoUnpaidGuestAsync(OrderingDbContext db, TableSession session, QrViewer viewer, CancellationToken ct)
    {
        var unpaid = db.Orders.AsNoTracking().Where(o => o.TableSessionId == session.Id && o.CustomerId == null && o.CashierId == null
            && o.PaymentStatus == PaymentStatus.Unpaid
            && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.NoShow && o.Status != OrderStatus.Unfulfillable);
        if (viewer.MemberId is null && viewer.GuestId is { } me)
        {
            unpaid = unpaid.Where(o => o.GuestOwnerId != me);
        }

        if (await unpaid.AnyAsync(ct))
        {
            throw new ConflictException("This table already has a guest who has not paid yet. Please ask the cashier.", "qr.table_has_guest");
        }
    }

    /// <summary>Remembers that the table is in use. At most one write a minute, so a busy cart does not turn into database traffic.</summary>
    private static async Task TouchAsync(OrderingDbContext db, TableSession session, ShopTime clock, CancellationToken ct)
    {
        if (clock.UtcNow - session.LastActivityAtUtc >= TimeSpan.FromMinutes(1))
        {
            session.Touch(clock.UtcNow);
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task<IResult> ScanAsync(
        ScanQrRequest r, HttpContext http, OrderingDbContext db, ITableQrClient tables, GuestSessionTokens tokens, ShopTime clock, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, "QrToken", r.QrToken, "QR code", 200);
        errors.ThrowIfAny();

        var table = await tables.LookupAsync(r.QrToken!, ct) ?? throw new NotFoundException("QR code", "scanned");
        if (!table.CanOrder)
        {
            throw new BusinessRuleException("qr.ordering_closed", "This table cannot take orders right now. Please ask the staff.");
        }

        var session = await db.TableSessions.FirstOrDefaultAsync(s => s.TenantId == table.TenantId && s.TableId == table.TableId && s.Status == TableSessionStatus.Open, ct);
        if (session is not null && await TableSessions.CloseIfFinishedAsync(db, session, clock.UtcNow, ct))
        {
            session = null;   // the last guests are done: the new guests start a sitting of their own
        }

        if (session is null)
        {
            session = new TableSession(table.TenantId, table.BranchId, table.TableId, table.TableCode, clock.UtcNow);
            db.TableSessions.Add(session);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Two phones scanned at the same moment: the other one opened the session first.
                db.Entry(session).State = EntityState.Detached;
                session = await db.TableSessions.FirstOrDefaultAsync(s => s.TenantId == table.TenantId && s.TableId == table.TableId && s.Status == TableSessionStatus.Open, ct)
                    ?? throw new DependencyUnavailableException("ordering");
            }
        }
        else
        {
            await TouchAsync(db, session, clock, ct);
        }

        // The same phone scanning its table again (it sends the token it already has) stays the same guest; any other scan is a new guest.
        var guestId = tokens.TryRead(http.Request.Headers[SessionHeader].FirstOrDefault(), out var previous, out var known) && previous == session.Id && known is { } same
            ? same
            : Guid.NewGuid();
        var user = http.RequestServices.GetRequiredService<ICurrentUser>();
        var member = user.IsInRole(AicosRoles.Customer) && user.TenantId == session.TenantId ? user.UserId : null;
        await EnsureNoUnpaidGuestAsync(db, session, new QrViewer(member, member is null ? guestId : null), ct);
        return Results.Ok(new ScanQrResponse(tokens.Create(session.Id, guestId), session.Id, session.TenantId, session.BranchId, session.TableId, session.TableCode, table.AreaName, session.OpenedAtUtc));
    }

    // ------------------------------------------------------------------ the cart
    private static async Task<QrCartView> ViewAsync(HttpContext http, TableSession session, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct) =>
        QrCartPricing.Price(session.Id, await cart.GetAsync(session.TenantId, CartOf(http, session), ct), await menu.GetSellableProductsAsync(session.BranchId, ct));

    private static async Task<QrCartView> GetCartAsync(
        HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct) =>
        await ViewAsync(http, await SessionAsync(http, db, tokens, clock, mustBeOpen: false, ct), cart, menu, ct);

    private static async Task<QrCartView> AddItemAsync(
        AddQrCartItemRequest r, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "ProductId", r.ProductId, "Product");
        if (r.Quantity is null or < 1 or > QrCartStore.MaxQuantity)
        {
            errors.Add("Quantity", $"Quantity must be between 1 and {QrCartStore.MaxQuantity}.");
        }

        CommonRules.MaxLength(errors, "Note", r.Note, "Item note", 300);
        errors.ThrowIfAny();

        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        var sellable = await menu.GetSellableProductsAsync(session.BranchId, ct);
        if (!sellable.TryGetValue(r.ProductId!.Value, out var product))
        {
            throw new BusinessRuleException("qr.item_unavailable", "This item is not on sale at this branch right now.");
        }

        OrderOptions.Resolve(product, r.OptionIds);   // refuse a bad choice now, not at checkout
        await cart.AddAsync(session.TenantId, CartOf(http, session), product.Id, r.Quantity!.Value, string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim(), r.OptionIds, ct);
        await TouchAsync(db, session, clock, ct);
        return QrCartPricing.Price(session.Id, await cart.GetAsync(session.TenantId, CartOf(http, session), ct), sellable);
    }

    private static async Task<QrCartView> SetQuantityAsync(
        Guid lineId, SetQrCartQuantityRequest r, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct)
    {
        if (r.Quantity is null or < 0 or > QrCartStore.MaxQuantity)
        {
            throw new ValidationFailedException("Quantity", $"Quantity must be between 0 (remove) and {QrCartStore.MaxQuantity}.");
        }

        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        if (!await cart.SetQuantityAsync(session.TenantId, CartOf(http, session), lineId, r.Quantity.Value, ct))
        {
            throw new NotFoundException("Cart item", lineId);
        }

        await TouchAsync(db, session, clock, ct);
        return await ViewAsync(http, session, cart, menu, ct);
    }

    private static async Task<QrCartView> RemoveItemAsync(
        Guid lineId, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct)
    {
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        await cart.SetQuantityAsync(session.TenantId, CartOf(http, session), lineId, 0, ct);
        return await ViewAsync(http, session, cart, menu, ct);
    }

    private static async Task<IResult> ClearCartAsync(HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, CancellationToken ct)
    {
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        await cart.ClearAsync(session.TenantId, CartOf(http, session), ct);
        return Results.NoContent();
    }

    /// <summary>
    /// What this server can do for a table phone, so the app turns a feature on only when it exists instead of guessing from error codes.
    /// <c>GuestBillLater</c> is true only when the switch <c>QrOrdering:GuestBillLater</c> is on: then a table-QR order goes to the bar at once and is paid with the session bill.
    /// </summary>
    private static object CapabilitiesAsync(IConfiguration configuration) => new
    {
        IdempotentCheckout = true,
        CartVersion = true,
        OrderByKey = true,
        CartUpsert = true,
        GuestBillLater = GuestBillLaterEnabled(configuration),
    };

    /// <summary>Feature switch (off by default): while off, orders from the table QR are paid before the bar makes them, exactly as before.</summary>
    private static bool GuestBillLaterEnabled(IConfiguration configuration) => configuration.GetValue<bool>("QrOrdering:GuestBillLater");

    /// <summary>Sets the quantity of a choice to an absolute value, creating the line when needed. Safe to repeat after a lost answer, unlike adding.</summary>
    private static async Task<QrCartView> UpsertItemAsync(
        UpsertQrCartItemRequest r, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, IMenuCatalogClient menu, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "ProductId", r.ProductId, "Product");
        if (r.Quantity is null or < 0 or > QrCartStore.MaxQuantity)
        {
            errors.Add("Quantity", $"Quantity must be between 0 (remove) and {QrCartStore.MaxQuantity}.");
        }

        CommonRules.MaxLength(errors, "Note", r.Note, "Item note", 300);
        errors.ThrowIfAny();

        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        var sellable = await menu.GetSellableProductsAsync(session.BranchId, ct);
        if (r.Quantity > 0)
        {
            if (!sellable.TryGetValue(r.ProductId!.Value, out var product))
            {
                throw new BusinessRuleException("qr.item_unavailable", "This item is not on sale at this branch right now.");
            }

            OrderOptions.Resolve(product, r.OptionIds);   // refuse a bad choice now, not at checkout
        }

        await cart.UpsertAsync(session.TenantId, CartOf(http, session), r.ProductId!.Value, r.Quantity!.Value, string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim(), r.OptionIds, ct);
        await TouchAsync(db, session, clock, ct);
        return QrCartPricing.Price(session.Id, await cart.GetAsync(session.TenantId, CartOf(http, session), ct), sellable);
    }

    // ------------------------------------------------------------------ checkout
    /// <summary>
    /// The cart becomes an order of the session (a second and third round are further orders). The cart is taken atomically, so a double tap or two
    /// phones pressing "order" at once make one order. When something in the cart cannot be ordered the cart is put back and nothing is created.
    /// </summary>
    private static async Task<IResult> CheckoutAsync(
        QrCheckoutRequest r,
        HttpContext http,
        OrderingDbContext db,
        ICurrentUser user,
        GuestSessionTokens tokens,
        ShopTime clock,
        QrCartStore cart,
        IMenuCatalogClient menu,
        IVoucherClient vouchers,
        OrderEventPublisher events,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.MaxLength(errors, "Note", r.Note, "Note", Order.NoteMaxLength);
        CommonRules.MaxLength(errors, "PromotionCode", r.PromotionCode, "Promotion code", 40);
        CommonRules.MaxLength(errors, "CartVersion", r.CartVersion, "Cart version", 64);
        errors.ThrowIfAny();
        var requestKey = QrCheckoutIdempotency.RequestKey(http);   // null: the phone sent no key and everything behaves as it always did

        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        await EnsureNoUnpaidGuestAsync(db, session, ViewerOf(http, session), ct);
        var stored = requestKey is null ? null : QrCheckoutIdempotency.StoredKey(session.Id, requestKey);
        if (stored is not null && await QrCheckoutIdempotency.FindAsync(db, session, stored, ct) is { } done)
        {
            return Replay(http, done, r);   // the same request again: the same order, and the cart is left alone
        }

        // An earlier attempt with this key may have taken the cart and died before the order was saved: carry on with what it took.
        var lines = stored is null ? null : await cart.GetPendingAsync(session.TenantId, CartOf(http, session), stored, ct);
        if (lines is null)
        {
            lines = await cart.TakeAsync(session.TenantId, CartOf(http, session), ct);
            if (lines.Count == 0)
            {
                // Another request with the same key may be saving the order right now.
                for (var attempt = 0; stored is not null && attempt < 4; attempt++)
                {
                    await Task.Delay(250, ct);
                    if (await QrCheckoutIdempotency.FindAsync(db, session, stored, ct) is { } late) return Replay(http, late, r);
                }

                throw new BusinessRuleException("qr.cart_empty", "The cart is empty, or this order was already sent.");
            }

            if (r.CartVersion is not null && r.CartVersion != QrCartPricing.VersionOf(lines))
            {
                await cart.RestoreAsync(session.TenantId, CartOf(http, session), lines, ct);
                throw new ConflictException("The cart changed since you reviewed it. Please check it again.", "qr.cart_changed");
            }

            if (stored is not null)
            {
                try
                {
                    await cart.SavePendingAsync(session.TenantId, CartOf(http, session), stored, lines, ct);
                }
                catch
                {
                    await cart.RestoreAsync(session.TenantId, CartOf(http, session), lines, ct);
                    throw;
                }
            }
        }

        Order? order = null;
        Order? replayed = null;
        var redeemed = false;
        try
        {
            var sellable = await menu.GetSellableProductsAsync(session.BranchId, ct);
            var view = QrCartPricing.Price(session.Id, lines, sellable);
            if (view.HasProblems)
            {
                throw new BusinessRuleException(
                    "qr.cart_has_problems",
                    $"Some items cannot be ordered right now: {string.Join(", ", view.Lines.Where(l => l.Problem is not null).Select(l => $"{l.ProductName} ({l.Problem})"))}. Please check your cart.");
            }

            var memberId = user.IsInRole(AicosRoles.Customer) && user.TenantId == session.TenantId ? user.UserId : null;
            order = new Order(session.TenantId, session.BranchId, OrderType.DineIn, clock.UtcNow, customerId: memberId, tableId: session.TableId, tableNumber: session.TableCode, note: r.Note?.Trim());
            order.AttachToTableSession(session.Id);
            if (GuestBillLaterEnabled(configuration)) order.MarkGuestBillLater();
            if (memberId is null && ViewerOf(http, session).GuestId is { } guest) order.MarkGuestOwner(guest);
            foreach (var line in lines)
            {
                var product = sellable[line.ProductId];
                var priced = OrderOptions.Resolve(product, line.OptionIds);
                order.AddItem(product.Id, product.Name, product.Price + priced.Surcharge, line.Quantity, line.Note, priced.Options);
            }

            // A code needs somebody to redeem it as: a guest without an account is asked to sign in first.
            if (!string.IsNullOrWhiteSpace(r.PromotionCode))
            {
                if (memberId is null)
                {
                    throw new BusinessRuleException("voucher.sign_in_required", "Sign in to use a voucher at the table.");
                }

                var quote = await vouchers.RedeemAsync(r.PromotionCode.Trim(), order.OriginalAmount, order.OrderCode, session.BranchId, memberId, ct);
                order.ApplyPromotion(quote.Code, quote.Discount);
                redeemed = true;
            }

            if (stored is not null) order.SetCounterRequestKey(stored);

            await TableSessionLock.RunAsync(db, session.TenantId, session.TableId, async () =>
            {
                if (db.Database.IsRelational()) await db.Entry(session).ReloadAsync(ct);
                if (!session.IsOpen || session.TableId != order.TableId)
                    throw new ConflictException("The table session changed or closed. Reload before ordering.", "qr.session_changed");
                // Under the table lock a concurrent request with the same key has either finished (we return its order) or not started.
                if (stored is not null && await QrCheckoutIdempotency.FindAsync(db, session, stored, ct) is { } already)
                {
                    replayed = already;
                    return true;
                }

                await TableSessions.EnsureCanAddRoundAsync(db, session.Id, ct);
                db.Orders.Add(order);
                session.Touch(clock.UtcNow);
                await db.SaveChangesAsync(ct);
                return true;
            }, ct);
        }
        catch
        {
            await cart.RestoreAsync(session.TenantId, CartOf(http, session), lines, ct);
            if (stored is not null) await cart.ClearPendingAsync(session.TenantId, CartOf(http, session), stored, ct);
            if (redeemed)
            {
                await events.CancelledAsync(order!.AbandonBeforeSave("The table order could not be saved.", clock.UtcNow), wasPaid: false, ct);   // gives the voucher back
            }

            throw;
        }

        if (replayed is not null)
        {
            if (redeemed)
            {
                await events.CancelledAsync(order!.AbandonBeforeSave("The same request was already saved.", clock.UtcNow), wasPaid: false, ct);   // gives the voucher back
            }

            return Replay(http, replayed, r);
        }

        if (stored is not null) await cart.ClearPendingAsync(session.TenantId, CartOf(http, session), stored, ct);
        await events.CreatedAsync(order, ct);
        return Results.Created($"/api/v1/orders/qr/orders", OrderResponse.From(order));
    }

    /// <summary>The order a repeated request already created: 200 with the same body, marked with <c>Idempotent-Replay</c>.</summary>
    private static IResult Replay(HttpContext http, Order order, QrCheckoutRequest r)
    {
        QrCheckoutIdempotency.EnsureSame(order, r);
        http.Response.Headers[QrCheckoutIdempotency.ReplayHeader] = "true";
        return Results.Ok(OrderResponse.From(order));
    }

    /// <summary>
    /// Asks what became of a checkout whose answer was lost: 200 with the order, 409 <c>qr.operation_pending</c> while it is still being saved,
    /// 404 <c>qr.operation_not_found</c> when nothing was ordered with this key at this table.
    /// </summary>
    private static async Task<OrderResponse> OrderByKeyAsync(
        string key, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, QrCartStore cart, CancellationToken ct)
    {
        var requestKey = key.Trim();
        QrCheckoutIdempotency.ValidateKey(requestKey);
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: false, ct);
        var stored = QrCheckoutIdempotency.StoredKey(session.Id, requestKey);
        if (await QrCheckoutIdempotency.FindAsync(db, session, stored, ct) is { } order)
        {
            return OrderResponse.From(order);
        }

        if (await cart.GetPendingAsync(session.TenantId, CartOf(http, session), stored, ct) is not null)
        {
            throw new ConflictException("The order for this request is still being processed. Ask again in a moment.", "qr.operation_pending");
        }

        throw new QrOperationNotFoundException();
    }

    // ------------------------------------------------------------------ what the table sees afterwards
    private static async Task<List<QrOrderStatus>> OrdersAsync(HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, CancellationToken ct)
    {
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: false, ct);
        var orders = await VisibleOrders(db.Orders.AsNoTracking().Include(o => o.Items).Where(o => o.TableSessionId == session.Id), ViewerOf(http, session)).OrderBy(o => o.CreatedAtUtc).ToListAsync(ct);
        return orders.Select(o => new QrOrderStatus(o.Id, o.OrderCode, o.Status, o.PaymentStatus, o.Items.Count, o.FinalAmount, o.CreatedAtUtc, o.ReadyAtUtc, o.DeliveredAtUtc)).ToList();
    }

    private static async Task<QrBillResponse> BillAsync(HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, CancellationToken ct) =>
        await ViewerBillAsync(http, db, await SessionAsync(http, db, tokens, clock, mustBeOpen: false, ct), ct);

    /// <summary>The bill as the caller at the table sees it: only their own orders (see <see cref="VisibleOrders"/>).</summary>
    private static Task<QrBillResponse> ViewerBillAsync(HttpContext http, OrderingDbContext db, TableSession session, CancellationToken ct) =>
        BuildBillAsync(db, session, ct, ViewerOf(http, session));

    private static async Task<QrBillResponse> BuildBillAsync(OrderingDbContext db, TableSession session, CancellationToken ct, QrViewer? viewer = null)
    {
        var all = db.Orders.AsNoTracking().Include(o => o.Items).ThenInclude(i => i.Options).AsSplitQuery()
            .Where(o => o.TableSessionId == session.Id);
        var orders = await (viewer is null ? all : VisibleOrders(all, viewer)).ToListAsync(ct);
        var locked = db.BillEnabled && await db.SessionCheckouts.AnyAsync(x => x.SessionId == session.Id, ct);
        var pending = db.CancellationGuardEnabled ? await db.Cancellations.AsNoTracking()
            .Where(x => x.SessionId == session.Id && x.CompletedAtUtc == null).Select(x => x.OrderId).ToListAsync(ct) : [];
        var result = QrBillResponse.From(session, orders);
        return result with { CheckoutLocked = locked || pending.Count > 0,
            Orders = result.Orders.Select(x => x with { CancellationPending = pending.Contains(x.OrderId) }).ToArray() };
    }

    // ------------------------------------------------------------------ paying from the table
    /// <summary>Tells the counter that this table wants to pay. Asking again only updates the method, so a second tap is harmless.</summary>
    private static async Task<IResult> RequestBillAsync(
        QrBillRequest r, HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, OrderEventPublisher events, CancellationToken ct)
    {
        var method = new[] { "Cash", "Transfer" }.FirstOrDefault(m => string.Equals(m, r.Method?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ValidationFailedException("Method", "Method must be Cash or Transfer.");
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        var bill = await ViewerBillAsync(http, db, session, ct);
        if (bill.Due <= 0)
        {
            throw new BusinessRuleException("qr.nothing_to_pay", "This table has nothing to pay.");
        }

        session.RequestBill(method, clock.UtcNow);
        await db.SaveChangesAsync(ct);
        await events.BillRequestedAsync(session, method, ct);
        return Results.NoContent();
    }

    /// <summary>The Payment service needs a signed-in caller. This token names the session as the caller: <see cref="OrderAccess"/> lets it read only this table's orders.</summary>
    private static async Task<QrPaymentAccessResponse> PaymentAccessAsync(
        HttpContext http, OrderingDbContext db, GuestSessionTokens tokens, ShopTime clock, JwtTokenService jwt, CancellationToken ct)
    {
        var session = await SessionAsync(http, db, tokens, clock, mustBeOpen: true, ct);
        var (token, expires) = jwt.CreateAccessToken(session.Id, $"Table {session.TableCode}", AicosRoles.Guest, session.BranchId, session.TenantId);
        return new QrPaymentAccessResponse(token, expires, session.BranchId);
    }

    // ------------------------------------------------------------------ staff
    private static async Task<List<TableSessionSummary>> ListSessionsAsync(OrderingDbContext db, ICurrentUser user, Guid? branchId, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var branch = BranchAccess.ResolveFilter(user, branchId);
        var query = db.TableSessions.AsNoTracking().Where(s => s.TenantId == tenantId && s.Status == TableSessionStatus.Open);
        if (branch is not null)
        {
            query = query.Where(s => s.BranchId == branch);
        }

        var sessions = await query.OrderBy(s => s.TableCode).ToListAsync(ct);
        var ids = sessions.Select(s => s.Id).ToList();
        var orders = await db.Orders.AsNoTracking().Include(o => o.Items).Where(o => o.TableSessionId != null && ids.Contains(o.TableSessionId.Value)).ToListAsync(ct);
        return sessions.Select(s =>
        {
            var mine = orders.Where(o => o.TableSessionId == s.Id && !o.IsVoided).ToList();
            return new TableSessionSummary(s.Id, s.BranchId, s.TableId, s.TableCode, s.Status, s.OpenedAtUtc, s.LastActivityAtUtc, mine.Count, mine.Where(o => !o.IsPaid).Sum(o => o.FinalAmount), s.BillRequestedAtUtc, s.BillRequestedMethod);
        }).ToList();
    }

    private static async Task<TableSession> StaffSessionAsync(OrderingDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var session = await db.TableSessions.FirstOrDefaultAsync(s => s.Id == id && s.TenantId == tenantId, ct) ?? throw new NotFoundException("Table session", id);
        BranchAccess.EnsureCanAccess(user, session.BranchId);
        return session;
    }

    private static async Task<QrBillResponse> StaffBillAsync(Guid id, OrderingDbContext db, ICurrentUser user, CancellationToken ct) =>
        await BuildBillAsync(db, await StaffSessionAsync(db, user, id, ct), ct);

    private static async Task<SessionCloseEligibility> CloseEligibilityAsync(Guid id, OrderingDbContext db, ICurrentUser user, IConfiguration config, SessionBillCloser closer, CancellationToken ct)
    {
        var session = await StaffSessionAsync(db, user, id, ct);
        return AICOS.BuildingBlocks.Security.BillingMachineAuth.Enabled(config)
            ? await closer.EligibilityAsync(session, ct) : await SessionCloseEligibility.ReadAsync(db, session, ct);
    }

    /// <summary>Never infer session settlement from per-order payment flags.</summary>
    private static async Task<IResult> CloseSessionAsync(Guid id, OrderingDbContext db, ICurrentUser user, ShopTime clock, OrderEventPublisher events, IConfiguration config, SessionBillCloser closer, CancellationToken ct)
    {
        var session = await StaffSessionAsync(db, user, id, ct);
        if (AICOS.BuildingBlocks.Security.BillingMachineAuth.Enabled(config) && await db.Orders.AnyAsync(o => o.TableSessionId == id, ct))
        {
            await closer.CloseAsync(session, ct);
            return Results.NoContent();
        }
        var lockedTable = session.TableId;
        return await TableSessionLock.RunAsync<IResult>(db, session.TenantId, lockedTable, async () =>
        {
            if (db.Database.IsRelational()) await db.Entry(session).ReloadAsync(ct);
            if (!session.IsOpen) return Results.NoContent();
            if (session.TableId != lockedTable)
                throw new ConflictException("The session moved to another table. Reload before closing.", "qr.session_changed");
            if (await TableSessions.HasUnsettledOrdersAsync(db, session.Id, ct))
                throw new ConflictException("Settle all rounds before closing the table session.", "qr.session_unsettled");
            // No authoritative session-bill/fulfillment close permit exists yet. Fail closed,
            // including cancelled paid rounds which can still have unresolved refunds.
            if (await db.Orders.AsNoTracking().AnyAsync(o => o.TableSessionId == session.Id, ct))
                throw new ConflictException("Session bill settlement and fulfilment must be verified before closing.", "qr.session_verification_required");
            session.Close(TableSessionCloseReason.Staff, clock.UtcNow);
            await db.SaveChangesAsync(ct);
            await events.SessionClosedAsync(session, ct);
            return Results.NoContent();
        }, ct);
    }
}

/// <summary>When a table session ends by itself.</summary>
public static class TableSessions
{
    public static Task<bool> HasUnsettledOrdersAsync(OrderingDbContext db, Guid sessionId, CancellationToken ct) =>
        db.Orders.AsNoTracking().AnyAsync(o => o.TableSessionId == sessionId
            && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.NoShow && o.Status != OrderStatus.Unfulfillable
            && o.PaymentStatus != PaymentStatus.Paid && o.PaymentStatus != PaymentStatus.Refunded, ct);

    /// <summary>Conservative legacy guard; an authoritative Bill freeze is still required for in-flight payments.</summary>
    public static async Task EnsureCanAddRoundAsync(OrderingDbContext db, Guid sessionId, CancellationToken ct)
    {
        var live = await db.Orders.AsNoTracking().Where(o => o.TableSessionId == sessionId
            && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.NoShow && o.Status != OrderStatus.Unfulfillable)
            .Select(o => o.PaymentStatus).ToListAsync(ct);
        if (live.Count > 0 && live.All(p => p is PaymentStatus.Paid or PaymentStatus.Refunded))
            throw new ConflictException("All rounds are settled. Complete service and close this session before starting a new one.", "qr.session_already_settled");
    }

    /// <summary>
    /// The open session of a table whose guests are gone: every order is paid and completed (or voided), only nobody pressed "close".
    /// It is closed here so the next guests, or the next counter round, start a session of their own instead of being refused.
    /// Returns true when it closed the session.
    /// </summary>
    public static async Task<bool> CloseIfFinishedAsync(OrderingDbContext db, TableSession session, DateTime now, CancellationToken ct)
    {
        var orders = await db.Orders.AsNoTracking().Where(o => o.TableSessionId == session.Id)
            .Select(o => new { o.Status, o.PaymentStatus }).ToListAsync(ct);
        static bool Voided(OrderStatus s) => s is OrderStatus.Cancelled or OrderStatus.NoShow or OrderStatus.Unfulfillable;
        var live = orders.Where(o => !Voided(o.Status)).ToList();
        if (orders.Count == 0 || !live.All(o => o.Status == OrderStatus.Completed && o.PaymentStatus is PaymentStatus.Paid or PaymentStatus.Refunded))
            return false;
        session.Close(live.Count == 0 ? TableSessionCloseReason.Staff : TableSessionCloseReason.Paid, now);
        await db.SaveChangesAsync(ct);
        return true;
    }


}

/// <summary>Closes table sessions nobody used for <c>Ordering:Qr:SessionIdleHours</c> (default 6) hours.</summary>
public sealed class TableSessionExpiryWorker(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration configuration, ILogger<TableSessionExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("BackgroundJobs:ExpiryEnabled", true)) return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var hours = int.TryParse(configuration["Ordering:Qr:SessionIdleHours"], out var h) && h is > 0 and <= 72 ? h : 6;
                await CloseIdleAsync(scope.ServiceProvider.GetRequiredService<OrderingDbContext>(), clock.GetUtcNow().UtcDateTime, TimeSpan.FromHours(hours), stoppingToken, scope.ServiceProvider.GetRequiredService<OrderEventPublisher>());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Closing idle table sessions failed; it is tried again in a few minutes.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static async Task<int> CloseIdleAsync(OrderingDbContext db, DateTime now, TimeSpan idle, CancellationToken ct, OrderEventPublisher? events = null)
    {
        var limit = now - idle;
        var candidates = await db.TableSessions.AsNoTracking()
            .Where(s => s.Status == TableSessionStatus.Open && s.LastActivityAtUtc < limit
                && !db.Orders.Any(o => o.TableSessionId == s.Id))
            .OrderBy(s => s.LastActivityAtUtc).Take(200).ToListAsync(ct);
        var count = 0;
        foreach (var candidate in candidates)
        {
            var closed = await TableSessionLock.RunAsync(db, candidate.TenantId, candidate.TableId, async () =>
            {
                var session = await db.TableSessions.FirstAsync(s => s.Id == candidate.Id, ct);
                if (db.Database.IsRelational()) await db.Entry(session).ReloadAsync(ct);
                if (!session.IsOpen || session.TableId != candidate.TableId || session.LastActivityAtUtc >= limit
                    || await db.Orders.AnyAsync(o => o.TableSessionId == session.Id, ct)) return false;
                session.Close(TableSessionCloseReason.Expired, now);
                await db.SaveChangesAsync(ct);
                if (events is not null) await events.SessionClosedAsync(session, ct);
                return true;
            }, ct);
            if (closed) count++;
        }
        return count;
    }
}
