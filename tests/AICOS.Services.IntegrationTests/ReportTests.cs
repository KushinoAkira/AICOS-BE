using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.ReportingAnalytics.Api;
using AICOS.ReportingAnalytics.Api.Persistence;

namespace AICOS.Services.IntegrationTests;

/// <summary>SCRUM-50: chain and branch reports built from order and payment events.</summary>
public sealed class ReportTests : IDisposable
{
    private const string Reports = "/api/v1/reporting";
    private const string Day = "from=2026-11-02&to=2026-11-02";

    private readonly ServiceFactory<ReportingAnalyticsService, ReportingAnalyticsDbContext> _f = new();
    private readonly Guid _tenant = ServiceFactory<ReportingAnalyticsService, ReportingAnalyticsDbContext>.DefaultTenantId;
    private readonly Guid _otherTenant = Guid.NewGuid();
    private readonly Guid _b1;
    private readonly Guid _b2;
    private readonly HttpClient _admin;
    private readonly HttpClient _otherAdmin;
    private readonly HttpClient _manager1;
    private readonly HttpClient _manager2;

    public ReportTests()
    {
        _b1 = _f.Branches.Add(_tenant, name: "Quận 1");
        _b2 = _f.Branches.Add(_tenant, name: "=Quận 3");
        _admin = _f.As(AicosRoles.BrandAdmin);
        _otherAdmin = _f.As(AicosRoles.BrandAdmin, tenantId: _otherTenant);
        _manager1 = _f.As(AicosRoles.BranchManager, _b1);
        _manager2 = _f.As(AicosRoles.BranchManager, _b2);
    }

    public void Dispose() => _f.Dispose();

    /// <summary>A UTC time on 2 November 2026 given as shop time (UTC+7).</summary>
    private static DateTime Local(int hour, int minute = 0, int dayOffset = 0) => new DateTime(2026, 11, 2, hour, minute, 0, DateTimeKind.Utc).AddHours(-7).AddDays(dayOffset);

    private async Task PlaceAsync(Guid order, Guid branch, decimal total, DateTime at, string type = "Takeaway", Guid? tenant = null) =>
        await _f.HandleAsync(new OrderCreatedIntegrationEvent(tenant ?? _tenant, order, "ORD-" + order.ToString()[..4], branch, null, null, null, null, type, total, false, null, [], at));

    private async Task PayAsync(Guid order, Guid branch, decimal amount, string method, DateTime at, Guid? tenant = null) =>
        await _f.HandleAsync(new PaymentSucceededEvent(tenant ?? _tenant, branch, Guid.NewGuid(), order, amount, method, at));

    private async Task SeedAsync()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var e = Guid.NewGuid();
        await PlaceAsync(a, _b1, 100_000, Local(9, 30), "DineIn");
        await PayAsync(a, _b1, 100_000, "Cash", Local(9, 40));
        await PlaceAsync(b, _b1, 60_000, Local(10, 10));
        await PayAsync(b, _b1, 60_000, "Momo", Local(10, 11));
        await _f.HandleAsync(new PaymentRefundedEvent(_tenant, _b1, Guid.NewGuid(), Guid.NewGuid(), b, 20_000, 20_000, "Momo"));
        await PlaceAsync(c, _b1, 30_000, Local(10, 40));                                                       // still unpaid
        await PlaceAsync(d, _b1, 45_000, Local(10, 50));
        await _f.HandleAsync(new OrderCancelledIntegrationEvent(_tenant, d, _b1, null, "x", false, [], Local(10, 55)));   // never paid: not an order
        await PlaceAsync(e, _b2, 40_000, Local(15, 5));
        await PayAsync(e, _b2, 40_000, "VietQR", Local(15, 6));
    }

    // ------------------------------------------------------------------ chain
    [Fact]
    public async Task The_chain_report_compares_branches_by_orders_and_revenue()
    {
        await SeedAsync();

        var report = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}");

        var totals = report.GetProperty("totals");
        (totals.GetProperty("orders").GetInt32(), totals.GetProperty("paidOrders").GetInt32()).Should().Be((4, 3));       // A, B, C and E; D was cancelled unpaid
        (totals.GetProperty("grossRevenue").GetDecimal(), totals.GetProperty("refunded").GetDecimal(), totals.GetProperty("netRevenue").GetDecimal()).Should().Be((200_000m, 20_000m, 180_000m));
        totals.GetProperty("averageOrderValue").GetDecimal().Should().Be(66_667);

        var branches = report.GetProperty("branches").EnumerateArray().ToList();
        branches.Should().HaveCount(2);
        branches[0].GetProperty("branchName").GetString().Should().Be("Quận 1");                                          // highest net revenue first
        (branches[0].GetProperty("orders").GetInt32(), branches[0].GetProperty("netRevenue").GetDecimal()).Should().Be((3, 140_000m));
        branches[0].GetProperty("revenueShare").GetDouble().Should().BeApproximately(77.8, 0.05);
        (branches[1].GetProperty("orders").GetInt32(), branches[1].GetProperty("netRevenue").GetDecimal()).Should().Be((1, 40_000m));
    }

    [Fact]
    public async Task Events_can_arrive_in_any_order_and_twice_and_a_brand_is_never_mixed_with_another()
    {
        var order = Guid.NewGuid();
        await PayAsync(order, _b1, 50_000, "Cash", Local(9, 1));                                                   // the payment arrives first
        await PlaceAsync(order, _b1, 50_000, Local(9, 0));
        await PlaceAsync(order, _b1, 50_000, Local(9, 0));
        await PayAsync(order, _b1, 50_000, "Cash", Local(9, 1));
        await PlaceAsync(order, _b1, 999_000, Local(9, 0), tenant: _otherTenant);                                  // an id clash from another brand is ignored
        await PlaceAsync(Guid.NewGuid(), _b1, 5_000, Local(9, 0), tenant: Guid.Empty);                             // the Guest QR flow has no brand yet

        var totals = (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("totals");

        (totals.GetProperty("orders").GetInt32(), totals.GetProperty("grossRevenue").GetDecimal()).Should().Be((1, 50_000m));
        (await _otherAdmin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("totals").GetProperty("orders").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Days_follow_the_shop_time_zone_not_utc()
    {
        await PlaceAsync(Guid.NewGuid(), _b1, 10_000, Local(23, 30));                                              // 16:30 UTC on the 2nd
        await PlaceAsync(Guid.NewGuid(), _b1, 10_000, Local(0, 30, dayOffset: 1));                                 // 17:30 UTC on the 2nd, but the 3rd in the shop

        (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("totals").GetProperty("orders").GetInt32().Should().Be(1);
        (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?from=2026-11-02&to=2026-11-03")).GetProperty("totals").GetProperty("orders").GetInt32().Should().Be(2);
    }

    // ------------------------------------------------------------------ branch
    [Fact]
    public async Task The_branch_report_shows_payment_methods_order_types_and_peak_hours()
    {
        await SeedAsync();

        var report = await _manager1.GetFromJsonAsync<JsonElement>($"{Reports}/branch?{Day}");

        report.GetProperty("branchName").GetString().Should().Be("Quận 1");
        var methods = report.GetProperty("paymentMethods").EnumerateArray().ToDictionary(m => m.GetProperty("method").GetString()!, m => m.GetProperty("netRevenue").GetDecimal());
        methods.Should().BeEquivalentTo(new Dictionary<string, decimal> { ["Cash"] = 100_000, ["Momo"] = 40_000 });
        var types = report.GetProperty("orderTypes").EnumerateArray().ToDictionary(t => t.GetProperty("orderType").GetString()!, t => t.GetProperty("orders").GetInt32());
        types.Should().BeEquivalentTo(new Dictionary<string, int> { ["DineIn"] = 1, ["Takeaway"] = 2 });

        var hours = report.GetProperty("hours").EnumerateArray().ToList();
        hours.Should().HaveCount(24);
        (hours[9].GetProperty("orders").GetInt32(), hours[10].GetProperty("orders").GetInt32(), hours[15].GetProperty("orders").GetInt32()).Should().Be((1, 2, 0));
        report.GetProperty("peakHours").EnumerateArray().Select(h => h.GetProperty("hour").GetInt32()).Should().Equal(10, 9);
        var day = report.GetProperty("days").EnumerateArray().Single();
        (day.GetProperty("orders").GetInt32(), day.GetProperty("grossRevenue").GetDecimal()).Should().Be((3, 160_000m));
    }

    [Fact]
    public async Task The_other_report_views_cover_the_chain_for_a_brand_admin_and_one_branch_for_a_manager()
    {
        await SeedAsync();

        var chainMethods = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/payment-methods?{Day}");
        chainMethods.EnumerateArray().Select(m => m.GetProperty("method").GetString()).Should().BeEquivalentTo("Cash", "Momo", "VietQR");
        chainMethods.EnumerateArray().Sum(m => m.GetProperty("share").GetDouble()).Should().BeApproximately(100, 0.2);
        (await _manager2.GetFromJsonAsync<JsonElement>($"{Reports}/payment-methods?{Day}")).EnumerateArray().Select(m => m.GetProperty("method").GetString()).Should().Equal("VietQR");
        (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/peak-hours?{Day}")).EnumerateArray().Sum(h => h.GetProperty("orders").GetInt32()).Should().Be(4);
        (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/peak-hours?{Day}&branchId={_b2}")).EnumerateArray().Sum(h => h.GetProperty("orders").GetInt32()).Should().Be(1);
    }

    // ------------------------------------------------------------------ access and input
    [Fact]
    public async Task Access_follows_roles_branches_and_brands()
    {
        await _manager1.GetAsync($"{Reports}/chain?{Day}").ShouldBe(403);                                         // the chain view is for the brand admin
        await _manager1.GetAsync($"{Reports}/branch?{Day}&branchId={_b2}").ShouldBe(403, "branch.forbidden");
        await _admin.GetAsync($"{Reports}/branch?{Day}").ShouldBe(400);                                           // a brand admin names the branch
        await _admin.GetAsync($"{Reports}/branch?{Day}&branchId={_b2}").ShouldBe(200);
        await _admin.GetAsync($"{Reports}/branch?{Day}&branchId={Guid.NewGuid()}").ShouldBe(400);
        await _otherAdmin.GetAsync($"{Reports}/branch?{Day}&branchId={_b1}").ShouldBe(400);                       // not their branch
        await _f.As(AicosRoles.Cashier, _b1).GetAsync($"{Reports}/branch?{Day}").ShouldBe(403);
        await _f.As(AicosRoles.Customer).GetAsync($"{Reports}/branch?{Day}").ShouldBe(403);
        await _f.As(AicosRoles.SuperAdmin).GetAsync($"{Reports}/chain?{Day}").ShouldBe(403);
        await _f.CreateClient().GetAsync($"{Reports}/chain?{Day}").ShouldBe(401);
    }

    [Fact]
    public async Task The_period_is_validated_and_defaults_to_today()
    {
        await _admin.GetAsync($"{Reports}/chain?from=2026-11-05&to=2026-11-01").ShouldBe(400);
        await _admin.GetAsync($"{Reports}/chain?from=2026-01-01&to=2026-12-31").ShouldBe(400);
        var today = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain");
        today.GetProperty("from").GetString().Should().Be(today.GetProperty("to").GetString());
    }

    [Fact]
    public async Task The_reports_can_be_exported_as_csv_that_cannot_run_a_formula()
    {
        await SeedAsync();

        var chain = await _admin.GetAsync($"{Reports}/chain/export?{Day}");
        var branch = await _manager1.GetAsync($"{Reports}/branch/export?{Day}");

        chain.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        var lines = (await chain.Content.ReadAsStringAsync()).TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
        lines[0].Should().StartWith("Branch,Orders,Paid orders");
        lines.Should().Contain("\"Quận 1\",3,2,160000,20000,140000,80000,77.8");
        lines.Should().Contain(l => l.StartsWith("\"'=Quận 3\""));                                                 // the leading = is neutralised
        lines.Should().Contain(l => l.StartsWith("TOTAL,4,3,200000,20000,180000"));
        lines.Should().Contain("Cancelled orders,Cancel rate %,Cancelled value").And.Contain("Discount orders,Discount amount");
        (await branch.Content.ReadAsStringAsync()).Should().Contain("Payment method,Orders").And.Contain("Cash").And.Contain("10:00,2");
        await _manager1.GetAsync($"{Reports}/chain/export?{Day}").ShouldBe(403);
    }

    // ------------------------------------------------------------------ insights
    private Task PlaceItemsAsync(Guid order, Guid branch, decimal total, DateTime at, decimal discount, string? code, params OrderItemDto[] items) =>
        _f.HandleAsync(new OrderCreatedIntegrationEvent(_tenant, order, "ORD-" + order.ToString()[..4], branch, null, null, null, null, "Takeaway", total, false, null, items, at,
            DiscountAmount: discount, PromotionCode: code));

    private static readonly Guid Latte = Guid.NewGuid();
    private static readonly Guid Tea = Guid.NewGuid();
    private static readonly Guid Cake = Guid.NewGuid();

    private async Task SeedInsightsAsync()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var e = Guid.NewGuid();
        await PlaceItemsAsync(a, _b1, 90_000, Local(9), 10_000, "SALE10", new OrderItemDto(Latte, "Latte", 50_000, 2, null, "Cà phê"));
        await PlaceItemsAsync(b, _b1, 60_000, Local(10), 0, null, new OrderItemDto(Latte, "Latte", 50_000, 1, null, "Cà phê"), new OrderItemDto(Tea, "Trà đào", 10_000, 1, null, "Trà"));
        await PlaceItemsAsync(c, _b1, 70_000, Local(11), 0, null, new OrderItemDto(Cake, "Bánh", 70_000, 1, null));
        await _f.HandleAsync(new OrderCancelledIntegrationEvent(_tenant, c, _b1, null, "Hết hàng", false, [], Local(11, 5), TotalAmount: 70_000));
        await PlaceItemsAsync(d, _b1, 20_000, Local(12), 0, null, new OrderItemDto(Tea, "Trà đào", 20_000, 1, null, "Trà"));
        await PayAsync(d, _b1, 20_000, "Cash", Local(12, 1));
        await _f.HandleAsync(new OrderCancelledIntegrationEvent(_tenant, d, _b1, null, " ", true, [], Local(12, 30), TotalAmount: 20_000));     // paid, then cancelled
        await PlaceItemsAsync(e, _b2, 40_000, Local(15), 0, null, new OrderItemDto(Tea, "Trà đào", 10_000, 4, null, "Trà"));
    }

    [Fact]
    public async Task Insights_list_best_sellers_categories_vouchers_and_cancellations()
    {
        await SeedInsightsAsync();

        var r = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}");

        var products = r.GetProperty("products").EnumerateArray().ToList();
        products.Select(p => p.GetProperty("name").GetString()).Should().Equal("Trà đào", "Latte");                          // 5 cups of tea, 3 of latte; the cancelled cake is left out
        (products[0].GetProperty("qty").GetInt32(), products[0].GetProperty("revenue").GetDecimal(), products[0].GetProperty("category").GetString()).Should().Be((5, 50_000m, "Trà"));
        (products[1].GetProperty("qty").GetInt32(), products[1].GetProperty("revenue").GetDecimal()).Should().Be((3, 150_000m));

        var categories = r.GetProperty("categories").EnumerateArray().ToList();
        categories.Select(c => c.GetProperty("category").GetString()).Should().Equal("Cà phê", "Trà");
        categories[0].GetProperty("share").GetDouble().Should().Be(75);
        categories[1].GetProperty("share").GetDouble().Should().Be(25);

        var discount = r.GetProperty("discount");
        (discount.GetProperty("orders").GetInt32(), discount.GetProperty("amount").GetDecimal()).Should().Be((1, 10_000m));
        var code = discount.GetProperty("byCode")[0];
        (code.GetProperty("code").GetString(), code.GetProperty("orders").GetInt32(), code.GetProperty("amount").GetDecimal()).Should().Be(("SALE10", 1, 10_000m));

        var cancelled = r.GetProperty("cancelled");
        (cancelled.GetProperty("orders").GetInt32(), cancelled.GetProperty("rate").GetDouble(), cancelled.GetProperty("value").GetDecimal()).Should().Be((2, 40, 90_000m));   // 2 of 5 orders
        var reasons = cancelled.GetProperty("byReason").EnumerateArray().Select(x => (x.GetProperty("reason").GetString(), x.GetProperty("orders").GetInt32())).ToList();
        reasons.Should().BeEquivalentTo(new[] { ("Hết hàng", 1), ("Không ghi lý do", 1) });
    }

    [Fact]
    public async Task A_product_without_a_category_is_filed_under_Khac_and_events_without_items_still_work()
    {
        await PlaceItemsAsync(Guid.NewGuid(), _b1, 70_000, Local(9), 0, null, new OrderItemDto(Cake, "Bánh", 70_000, 1, null));
        await PlaceAsync(Guid.NewGuid(), _b1, 10_000, Local(10));                                                       // an old event: no items, no discount

        var r = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}");

        r.GetProperty("categories")[0].GetProperty("category").GetString().Should().Be("Khác");
        r.GetProperty("products").GetArrayLength().Should().Be(1);
        r.GetProperty("cancelled").GetProperty("rate").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task Insights_follow_the_branch_scope_and_the_period_limit()
    {
        await SeedInsightsAsync();

        var b2 = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}&branchId={_b2}");
        b2.GetProperty("products").GetArrayLength().Should().Be(1);
        b2.GetProperty("cancelled").GetProperty("orders").GetInt32().Should().Be(0);

        (await _manager2.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}")).GetProperty("products").GetArrayLength().Should().Be(1);
        (await _manager1.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}")).GetProperty("products").GetArrayLength().Should().Be(2);
        await _manager1.GetAsync($"{Reports}/insights?{Day}&branchId={_b2}").ShouldBe(403);
        (await _otherAdmin.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}")).GetProperty("products").GetArrayLength().Should().Be(0);
        await _admin.GetAsync($"{Reports}/insights?from=2026-01-01&to=2026-12-31").ShouldBe(400);
        await _f.CreateClient().GetAsync($"{Reports}/insights?{Day}").ShouldBe(401);
    }

    [Fact]
    public async Task The_chain_report_adds_up_its_days_over_all_branches()
    {
        await SeedAsync();

        var days = (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("days").EnumerateArray().ToList();

        days.Should().ContainSingle();
        (days[0].GetProperty("orders").GetInt32(), days[0].GetProperty("grossRevenue").GetDecimal()).Should().Be((4, 200_000m));
    }

    [Fact]
    public async Task The_items_backfill_only_fills_an_order_without_items()
    {
        var old = Guid.NewGuid();
        var kept = Guid.NewGuid();
        await PlaceAsync(old, _b1, 50_000, Local(9));                                                                    // placed before items were kept
        await PlaceItemsAsync(kept, _b1, 60_000, Local(10), 0, null, new OrderItemDto(Tea, "Trà đào", 60_000, 1, null, "Trà"));

        var latte = new OrderItemDto(Latte, "Latte", 50_000, 1, null, "Cà phê");
        await _f.HandleAsync(new OrderItemsBackfillIntegrationEvent(_tenant, old, _b1, [latte]));
        await _f.HandleAsync(new OrderItemsBackfillIntegrationEvent(_tenant, kept, _b1, [latte with { Quantity = 9 }]));        // already has items: left alone
        await _f.HandleAsync(new OrderItemsBackfillIntegrationEvent(_tenant, Guid.NewGuid(), _b1, [latte]));                   // unknown order: not created
        await _f.HandleAsync(new OrderItemsBackfillIntegrationEvent(_otherTenant, old, _b1, [latte with { Quantity = 7 }]));   // other brand: ignored
        await _f.HandleAsync(new OrderItemsBackfillIntegrationEvent(_tenant, old, _b1, [latte with { Quantity = 5 }]));        // repeated: no change

        var insights = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/insights?{Day}");
        var products = insights.GetProperty("products").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("qty").GetInt32());
        products.Should().BeEquivalentTo(new Dictionary<string, int> { ["Latte"] = 1, ["Trà đào"] = 1 });
        (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("days")[0].GetProperty("orders").GetInt32().Should().Be(2);
    }
    [Fact]
    public async Task Finance_splits_list_price_discount_and_money_taken_and_leaves_out_paid_orders_that_were_cancelled()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = Guid.NewGuid();
        await PlaceItemsAsync(a, _b1, 90_000, Local(9), 10_000, "SALE10", new OrderItemDto(Latte, "Latte", 50_000, 2, null, "Cà phê"));
        await PayAsync(a, _b1, 90_000, "Cash", Local(9, 5));
        await PlaceItemsAsync(b, _b1, 60_000, Local(10), 0, null, new OrderItemDto(Tea, "Trà đào", 60_000, 1, null, "Trà"));
        await PayAsync(b, _b1, 60_000, "Momo", Local(10, 5));
        await PlaceItemsAsync(d, _b1, 20_000, Local(12), 0, null, new OrderItemDto(Tea, "Trà đào", 20_000, 1, null, "Trà"));
        await PayAsync(d, _b1, 20_000, "Cash", Local(12, 1));
        await _f.HandleAsync(new OrderCancelledIntegrationEvent(_tenant, d, _b1, null, "Khách đổi ý", true, [], Local(12, 30), TotalAmount: 20_000));

        var r = await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/finance?{Day}");

        var breakdown = r.GetProperty("breakdown");
        (breakdown.GetProperty("listRevenue").GetDecimal(), breakdown.GetProperty("discount").GetDecimal(), breakdown.GetProperty("netRevenue").GetDecimal(), breakdown.GetProperty("paidOrders").GetInt32())
            .Should().Be((160_000m, 10_000m, 150_000m, 2));
        var cancelled = r.GetProperty("paidThenCancelled");
        (cancelled.GetProperty("orders").GetInt32(), cancelled.GetProperty("amount").GetDecimal()).Should().Be((1, 20_000m));

        var monday = r.GetProperty("weekdays")[0];
        (monday.GetProperty("weekday").GetInt32(), monday.GetProperty("days").GetInt32(), monday.GetProperty("orders").GetInt32(), monday.GetProperty("revenue").GetDecimal()).Should().Be((1, 1, 2, 150_000m));
        r.GetProperty("weekdays").GetArrayLength().Should().Be(7);
        var type = r.GetProperty("orderTypes").EnumerateArray().Single();
        (type.GetProperty("orderType").GetString(), type.GetProperty("orders").GetInt32(), type.GetProperty("revenue").GetDecimal()).Should().Be(("Takeaway", 2, 150_000m));

        var totals = (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/chain?{Day}")).GetProperty("totals");
        (totals.GetProperty("orders").GetInt32(), totals.GetProperty("grossRevenue").GetDecimal()).Should().Be((2, 150_000m));
        await _manager2.GetAsync($"{Reports}/finance?{Day}&branchId={_b1}").ShouldBe(403);
    }

    [Fact]
    public async Task Finance_counts_an_order_that_was_only_seen_paid_under_its_order_type()
    {
        var onlyPaid = Guid.NewGuid();
        await PayAsync(onlyPaid, _b1, 122_000, "Cash", Local(9));                                                       // its created event never arrived

        var types = (await _admin.GetFromJsonAsync<JsonElement>($"{Reports}/finance?{Day}")).GetProperty("orderTypes").EnumerateArray().ToList();

        var t = types.Single();
        (t.GetProperty("orders").GetInt32(), t.GetProperty("revenue").GetDecimal()).Should().Be((1, 122_000m));
    }
}
