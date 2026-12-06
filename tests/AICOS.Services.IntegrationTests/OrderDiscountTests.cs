using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AICOS.Services.IntegrationTests;

/// <summary>Stands in for what Payment says about the money of an order.</summary>
public sealed class FakeOrderPayments : IOrderPaymentProbe
{
    public OrderPaymentState State { get; set; } = new(false, 0, false);

    public Exception? Fail { get; set; }

    public List<Guid> Asked { get; } = [];

    public Task<OrderPaymentState> ReadAsync(Guid orderId, CancellationToken ct)
    {
        Asked.Add(orderId);
        return Fail is null ? Task.FromResult(State) : Task.FromException<OrderPaymentState>(Fail);
    }
}

/// <summary>The manual discount of a takeaway or counter order. HTTP handlers with EF InMemory, test JWT and explicit service/actor doubles.</summary>
public sealed class OrderDiscountTests : IDisposable
{
    private const string Orders = "/api/v1/orders";

    private readonly FakeMenu _menu = new();
    private readonly FakeVouchers _vouchers = new();
    private readonly FakeOrderPayments _payments = new();
    private readonly DiscountActorDouble _actor = new();
    private readonly ServiceFactory<OrderingService, OrderingDbContext> _f;
    private readonly Guid _tenant = ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId;
    private readonly Guid _branch;
    private readonly Guid _otherBranch;
    private readonly Guid _latte;
    private readonly Guid _bacXiu;
    private readonly HttpClient _cashier;
    private readonly HttpClient _otherCashier;
    private readonly HttpClient _customer;

    public OrderDiscountTests() : this(new Dictionary<string, string?> { ["SessionDiscount:Enabled"] = "true" })
    {
    }

    private OrderDiscountTests(Dictionary<string, string?> settings)
    {
        _f = new ServiceFactory<OrderingService, OrderingDbContext>(services =>
        {
            services.RemoveAll<IMenuCatalogClient>();
            services.AddSingleton<IMenuCatalogClient>(_menu);
            services.RemoveAll<IVoucherClient>();
            services.AddSingleton<IVoucherClient>(_vouchers);
            services.RemoveAll<IOrderPaymentProbe>();
            services.AddSingleton<IOrderPaymentProbe>(_payments);
            services.RemoveAll<IDiscountActorVerifier>();
            services.AddSingleton<IDiscountActorVerifier>(_actor);
        }, settings: settings, environmentName: "Development");
        _branch = _f.Branches.Add(_tenant, name: "Quận 1");
        _otherBranch = _f.Branches.Add(_tenant, name: "Quận 3");
        _latte = _menu.Add(_branch, "Latte", 55_000);
        _bacXiu = _menu.Add(_branch, "Bạc xỉu", 29_000);
        _cashier = _f.As(AicosRoles.Cashier, _branch, Guid.NewGuid());
        _otherCashier = _f.As(AicosRoles.Cashier, _otherBranch, Guid.NewGuid());
        _customer = _f.As(AicosRoles.Customer, userId: Guid.NewGuid());
    }

    public void Dispose() => _f.Dispose();

    // 2 x 55,000 + 29,000
    private const decimal Subtotal = 139_000;

    private async Task<Guid> NewOrderAsync(string type = "Takeaway", string? promo = null) => (await _cashier.PostOk(Orders, new
    {
        branchId = _branch,
        type,
        deliveryAddress = type == "Delivery" ? "1 Test Street" : null,
        promotionCode = promo,
        items = new object[] { new { productId = _latte, quantity = 2 }, new { productId = _bacXiu, quantity = 1 } },
    })).Id();

    private static string PathOf(Guid order) => $"{Orders}/{order}/manual-discount";

    private Task<OrderDiscountView?> Read(Guid order, HttpClient? client = null) =>
        (client ?? _cashier).GetFromJsonAsync<OrderDiscountView>(PathOf(order));

    private static Task<HttpResponseMessage> Set(HttpClient client, Guid order, OrderDiscountView view, decimal value,
        string mode = "AMOUNT", string? key = null, string reason = "Khách quen của quán")
    {
        var request = new HttpRequestMessage(HttpMethod.Put, PathOf(order))
        { Content = JsonContent.Create(new SetOrderDiscount(view.Fingerprint, view.Revision, mode, value, reason)) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        return client.SendAsync(request);
    }

    private async Task<decimal> FinalAmount(Guid order) =>
        (await _cashier.GetFromJsonAsync<JsonElement>($"{Orders}/{order}")).GetProperty("finalAmount").GetDecimal();

    [Fact]
    public async Task A_new_counter_order_can_be_discounted_and_shows_its_totals()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        view.CanEdit.Should().BeTrue();
        view.ReasonCode.Should().BeNull();
        view.Subtotal.Should().Be(Subtotal);
        view.Discount.Should().Be(0);
        view.Total.Should().Be(Subtotal);
        view.Revision.Should().Be(0);
        view.Fingerprint.Should().HaveLength(64);
    }

    [Fact]
    public async Task Amount_then_percent_replaces_instead_of_stacking_and_zero_removes_with_audit()
    {
        var order = await NewOrderAsync();
        var start = (await Read(order))!;
        (await Set(_cashier, order, start, 10_000)).EnsureSuccessStatusCode();
        var first = (await Read(order))!;
        first.Discount.Should().Be(10_000);
        first.Total.Should().Be(Subtotal - 10_000);
        first.Mode.Should().Be("AMOUNT");
        first.Revision.Should().Be(1);
        // Payment takes this amount from the order, so the order itself must say it.
        (await FinalAmount(order)).Should().Be(Subtotal - 10_000);

        (await Set(_cashier, order, first, 10, "PERCENT")).EnsureSuccessStatusCode();
        var second = (await Read(order))!;
        second.Discount.Should().Be(13_900);
        second.Total.Should().Be(Subtotal - 13_900);
        second.Revision.Should().Be(2);
        second.Mode.Should().Be("PERCENT");
        second.Value.Should().Be(10);

        (await Set(_cashier, order, second, 0)).EnsureSuccessStatusCode();
        var removed = (await Read(order))!;
        removed.Total.Should().Be(Subtotal);
        removed.Revision.Should().Be(3);
        (await FinalAmount(order)).Should().Be(Subtotal);

        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var events = await db.OrderDiscountEvents.OrderBy(x => x.Revision).ToListAsync();
        events.Select(x => (x.BeforeAmount, x.AfterAmount)).Should().Equal((0, 10_000), (10_000, 13_900), (13_900, 0));
        events.Should().OnlyContain(x => x.Reason == "Khách quen của quán" && x.OrderId == order);
    }

    [Fact]
    public async Task A_discount_on_one_order_leaves_other_orders_alone()
    {
        var first = await NewOrderAsync();
        var second = await NewOrderAsync();
        (await Set(_cashier, first, (await Read(first))!, 20_000)).EnsureSuccessStatusCode();
        (await FinalAmount(second)).Should().Be(Subtotal);
        (await Read(second))!.Revision.Should().Be(0);
    }

    [Fact]
    public async Task Lost_response_retry_returns_one_receipt_and_a_changed_body_is_a_conflict()
    {
        var order = await NewOrderAsync();
        var before = (await Read(order))!;
        (await Set(_cashier, order, before, 12_345, key: "same-discount-key")).EnsureSuccessStatusCode();
        var retry = await Set(_cashier, order, before, 12_345, key: "same-discount-key");
        retry.EnsureSuccessStatusCode();
        (await retry.Content.ReadFromJsonAsync<OrderDiscountView>())!.Replay.Should().BeTrue();
        await Set(_cashier, order, before, 12_346, key: "same-discount-key").ShouldBe(409, "discount.key_conflict");
        (await Read(order))!.Revision.Should().Be(1);
        (await FinalAmount(order)).Should().Be(Subtotal - 12_345);
    }

    [Fact]
    public async Task A_quote_that_is_out_of_date_is_refused()
    {
        var order = await NewOrderAsync();
        var seen = (await Read(order))!;
        (await Set(_cashier, order, seen, 5_000)).EnsureSuccessStatusCode();
        await Set(_cashier, order, seen, 8_000).ShouldBe(409, "discount.stale");
        (await Read(order))!.Discount.Should().Be(5_000);
    }

    [Fact]
    public async Task The_bar_finishing_the_drink_does_not_make_the_quote_stale()
    {
        var order = await NewOrderAsync();
        var seen = (await Read(order))!;
        var code = (await _cashier.GetFromJsonAsync<JsonElement>($"{Orders}/{order}")).GetProperty("orderCode").GetString()!;
        await _f.HandleAsync(new KitchenOrderReadyIntegrationEvent(_tenant, Guid.NewGuid(), order, code, _branch, "T1", DateTime.UtcNow));
        (await Set(_cashier, order, seen, 5_000)).EnsureSuccessStatusCode();
        (await FinalAmount(order)).Should().Be(Subtotal - 5_000);
    }

    [Theory]
    [InlineData(-1, "AMOUNT", 400)]
    [InlineData(1.5, "AMOUNT", 400)]
    [InlineData(139_000, "AMOUNT", 409)]
    [InlineData(200_000, "AMOUNT", 409)]
    [InlineData(100, "PERCENT", 409)]
    [InlineData(101, "PERCENT", 409)]
    [InlineData(1.001, "PERCENT", 400)]
    [InlineData(10, "INVALID", 400)]
    public async Task An_invalid_discount_changes_nothing(decimal value, string mode, int status)
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        await Set(_cashier, order, view, value, mode).ShouldBe(status);
        (await FinalAmount(order)).Should().Be(Subtotal);
        (await Read(order))!.Revision.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ngắn")]
    public async Task A_reason_is_required(string reason)
    {
        var order = await NewOrderAsync();
        await Set(_cashier, order, (await Read(order))!, 1_000, reason: reason).ShouldBe(400);
    }

    [Fact]
    public async Task A_missing_request_key_is_refused()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        var request = new HttpRequestMessage(HttpMethod.Put, PathOf(order))
        { Content = JsonContent.Create(new SetOrderDiscount(view.Fingerprint, view.Revision, "AMOUNT", 1_000, "Khách quen của quán")) };
        await _cashier.SendAsync(request).ShouldBe(400);
    }

    [Fact]
    public async Task A_payment_that_depends_on_the_amount_blocks_the_discount()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        _payments.State = new OrderPaymentState(HasPendingPayments: true, 0, false);
        var blocked = (await Read(order))!;
        blocked.CanEdit.Should().BeFalse();
        blocked.ReasonCode.Should().Be("discount.payment_started");
        await Set(_cashier, order, view, 5_000).ShouldBe(409, "discount.payment_started");
        _payments.State = new OrderPaymentState(false, 0, HasUnresolvedRefunds: true);
        await Set(_cashier, order, view, 5_000).ShouldBe(409, "discount.payment_started");
        _payments.State = new OrderPaymentState(false, NetReceived: 100, false);
        await Set(_cashier, order, view, 5_000).ShouldBe(409, "discount.payment_started");
        (await FinalAmount(order)).Should().Be(Subtotal);

        // A QR that was cancelled and verified unpaid holds nothing: the discount may go ahead again.
        _payments.State = new OrderPaymentState(false, 0, false);
        (await Set(_cashier, order, view, 5_000)).EnsureSuccessStatusCode();
        (await FinalAmount(order)).Should().Be(Subtotal - 5_000);
    }

    [Fact]
    public async Task When_payment_cannot_be_asked_a_read_says_so_and_a_change_does_not_go_ahead()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        _payments.Fail = new DependencyUnavailableException("payment");
        var unknown = (await Read(order))!;
        unknown.CanEdit.Should().BeFalse();
        unknown.ReasonCode.Should().Be("discount.payment_unknown");
        await Set(_cashier, order, view, 5_000).ShouldBe(503);
        (await FinalAmount(order)).Should().Be(Subtotal);
    }

    [Fact]
    public async Task A_paid_order_cannot_be_discounted()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        await _f.HandleAsync(new PaymentSucceededEvent(_tenant, _branch, Guid.NewGuid(), order, Subtotal, "Cash", _f.Clock.Now.UtcDateTime));
        var locked = (await Read(order))!;
        locked.CanEdit.Should().BeFalse();
        locked.ReasonCode.Should().Be("discount.order_locked");
        await Set(_cashier, order, view, 5_000).ShouldBe(409, "discount.order_locked");
        (await FinalAmount(order)).Should().Be(Subtotal);
    }

    [Fact]
    public async Task A_cancelled_order_cannot_be_discounted()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        await _cashier.Post($"{Orders}/{order}/cancel", new { reason = "Khách đổi ý" }).ShouldBe(200);
        (await Read(order))!.ReasonCode.Should().Be("discount.order_locked");
        await Set(_cashier, order, view, 5_000).ShouldBe(409);
    }

    [Fact]
    public async Task An_order_with_a_promotion_cannot_also_get_a_manual_discount()
    {
        _vouchers.Percent["GIAM10"] = 10;
        var order = await NewOrderAsync(promo: "GIAM10");
        var view = (await Read(order))!;
        view.CanEdit.Should().BeFalse();
        view.ReasonCode.Should().Be("discount.promotion_exists");
        await Set(_cashier, order, view, 5_000).ShouldBe(409, "discount.promotion_exists");
    }

    [Fact]
    public async Task Only_takeaway_and_counter_orders_are_covered_here()
    {
        var delivery = await NewOrderAsync("Delivery");
        var view = (await Read(delivery))!;
        view.CanEdit.Should().BeFalse();
        view.ReasonCode.Should().Be("discount.not_supported");
        await Set(_cashier, delivery, view, 5_000).ShouldBe(409, "discount.not_supported");
    }

    [Fact]
    public async Task Another_branch_a_customer_and_a_stranger_are_kept_out()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        await _otherCashier.GetAsync(PathOf(order)).ShouldBe(403);
        await Set(_otherCashier, order, view, 5_000).ShouldBe(403);
        await _customer.GetAsync(PathOf(order)).ShouldBe(403);
        await Set(_customer, order, view, 5_000).ShouldBe(403);
        await _f.CreateClient().GetAsync(PathOf(order)).ShouldBe(401);
        await _cashier.GetAsync(PathOf(Guid.NewGuid())).ShouldBe(404);
        (await FinalAmount(order)).Should().Be(Subtotal);
    }

    [Fact]
    public async Task An_account_that_changed_since_sign_in_cannot_discount()
    {
        var order = await NewOrderAsync();
        var view = (await Read(order))!;
        _actor.Allowed = false;
        await _cashier.GetAsync(PathOf(order)).ShouldBe(403, "discount.actor_changed");
        await Set(_cashier, order, view, 5_000).ShouldBe(403, "discount.actor_changed");
    }

    [Fact]
    public async Task The_endpoints_are_off_when_the_switch_is_off()
    {
        using var off = new OrderDiscountTests(new Dictionary<string, string?> { ["SessionDiscount:Enabled"] = "false" });
        var order = await off.NewOrderAsync();
        await off._cashier.GetAsync(PathOf(order)).ShouldBe(503);
    }

    [Fact]
    public async Task Its_own_switch_wins_over_the_table_discount_switch()
    {
        using var on = new OrderDiscountTests(new Dictionary<string, string?>
        { ["SessionDiscount:Enabled"] = "false", ["OrderDiscount:Enabled"] = "true" });
        var order = await on.NewOrderAsync();
        (await on.Read(order, on._cashier))!.CanEdit.Should().BeTrue();
        using var off = new OrderDiscountTests(new Dictionary<string, string?>
        { ["SessionDiscount:Enabled"] = "true", ["OrderDiscount:Enabled"] = "false" });
        var other = await off.NewOrderAsync();
        await off._cashier.GetAsync(PathOf(other)).ShouldBe(503);
    }
}
