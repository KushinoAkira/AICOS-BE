using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using AICOS.Payments.Api.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using static AICOS.Services.IntegrationTests.ApprovedCases.OrderingRig;
using Kitchen = AICOS.KitchenOperations.Api.Domain.Entities.KitchenTicket;
using KitchenStatus = AICOS.KitchenOperations.Api.Domain.Enums.KitchenTicketStatus;
using OrderEnums = AICOS.Ordering.Api.Domain.Enums;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

/// <summary>Test cases revised in TASK 10. One method per test case ID.</summary>
public sealed class RevisedCaseTests
{
    private static readonly DateTime At = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);

    private static Order Takeaway()
    {
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), OrderEnums.OrderType.Takeaway, At);
        order.AddItem(Guid.NewGuid(), "Latte", 45_000, 1);
        order.SchedulePickup(At.AddHours(2), At.AddMinutes(15), null);
        return order;
    }

    private static void Pay(Order order, DateTime at) => order.MarkAsPaid(OrderEnums.PaymentMethod.EWallet, "Mock", Guid.NewGuid(), at);

    [Fact(DisplayName = "TC-015 a takeaway order is confirmed only when it is paid")]
    public void Tc015()
    {
        var order = Takeaway();
        (order.Status, order.PaymentStatus).Should().Be((OrderEnums.OrderStatus.Pending, OrderEnums.PaymentStatus.Unpaid));

        Pay(order, At.AddMinutes(5));

        (order.Status, order.PaymentStatus).Should().Be((OrderEnums.OrderStatus.Confirmed, OrderEnums.PaymentStatus.Paid));
        order.PaidAtUtc.Should().Be(At.AddMinutes(5));
    }

    [Fact(DisplayName = "TC-017 a payment after the takeaway order timed out does not confirm it")]
    public void Tc017()
    {
        var order = Takeaway();
        order.ReleaseIfPaymentOverdue(At.AddMinutes(15)).Should().BeTrue();

        Pay(order, At.AddMinutes(20));

        (order.Status, order.RefundStatus).Should().Be((OrderEnums.OrderStatus.Cancelled, OrderEnums.RefundStatus.Needed));
        Pay(order, At.AddMinutes(30));
        order.PaidAtUtc.Should().Be(At.AddMinutes(20));
    }

    [Fact(DisplayName = "TC-019 brewing starts only from a pending ticket")]
    public void Tc019()
    {
        static Kitchen Ticket() => new(Guid.NewGuid(), Guid.NewGuid(), "E-1", Guid.NewGuid(), null, "Takeaway", true);
        var brewing = Ticket();
        brewing.StartBrewing(At);
        brewing.Status.Should().Be(KitchenStatus.Brewing);

        var ready = Ticket();
        ready.MarkReadyForPickup(At);
        var completed = Ticket();
        completed.MarkReadyForPickup(At);
        completed.Complete(At);

        foreach (var ticket in new[] { brewing, ready, completed })
        {
            var before = ticket.Status;
            ticket.Invoking(t => t.StartBrewing(At)).Should().Throw<BusinessRuleException>().Which.ErrorCode.Should().Be("ticket.not_pending");
            ticket.Status.Should().Be(before);
        }
    }

    [Fact(DisplayName = "TC-022 an empty, missing or truncated payment signature does not verify")]
    public void Tc022()
    {
        var signature = WebhookSignature.Compute("unit-secret", "evt-1", "tx-1", "paid", 100_000m);
        bool Verify(string? value) => WebhookSignature.Verify("unit-secret", "evt-1", "tx-1", "paid", 100_000m, value!);

        Verify(signature).Should().BeTrue();
        Verify(null).Should().BeFalse();
        Verify("").Should().BeFalse();
        Verify(signature[..^1]).Should().BeFalse();
    }

    [Fact(DisplayName = "TC-024 the customer may cancel a pending or confirmed order before the lock")]
    public void Tc024()
    {
        var pending = Takeaway();
        var confirmed = Takeaway();
        Pay(confirmed, At);
        confirmed.Status.Should().Be(OrderEnums.OrderStatus.Confirmed);

        foreach (var order in new[] { pending, confirmed })
        {
            order.Invoking(o => o.EnsureCustomerCanCancel(At, null)).Should().NotThrow();
            order.Invoking(o => o.EnsureCustomerCanCancel(At, At.AddHours(1))).Should().NotThrow();
        }

        pending.CancelByCustomer("x", At, null).Should().BeFalse();
        confirmed.CancelByCustomer("x", At, null).Should().BeTrue();
        pending.Status.Should().Be(OrderEnums.OrderStatus.Cancelled);
        confirmed.RefundStatus.Should().Be(OrderEnums.RefundStatus.RefundPending);
    }

    /// <summary>The Customer service answers 404 for a code it does not know.</summary>
    private sealed class UnknownVoucher : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { errorCode = "not_found" }) });
        }
    }

    [Fact(DisplayName = "TC-039 a counter order with wrong data is refused")]
    public async Task Tc039()
    {
        var menu = new FakeMenu();
        var customerService = new UnknownVoucher();
        using var f = new ServiceFactory<OrderingService, OrderingDbContext>(services =>
        {
            services.RemoveAll<IMenuCatalogClient>();
            services.AddSingleton<IMenuCatalogClient>(menu);
            services.Configure<HttpClientFactoryOptions>(nameof(IVoucherClient),
                o => o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = customerService));
        });
        var branch = f.Branches.Add(ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId, name: "B1");
        var latte = menu.Add(branch, "Latte", 45_000);
        var soldOut = menu.Add(branch, "Mocha", 50_000);
        menu.SoldOut(branch, soldOut);
        var cashier = f.As(AicosRoles.Cashier, branch);
        object Order(object[] items, string? promo = null) => new { type = "Takeaway", items, promotionCode = promo };
        object Line(Guid product, int quantity = 1) => new { productId = product, quantity };

        await cashier.Post(Orders, Order([])).FieldError("Items");
        await cashier.Post(Orders, Order([Line(latte, 0)])).FieldError("Items");
        await cashier.Post(Orders, Order([Line(latte, 100)])).FieldError("Items");
        await cashier.Post(Orders, Order(Enumerable.Range(0, 51).Select(_ => Line(latte)).ToArray())).FieldError("Items");
        await cashier.Post(Orders, Order([Line(soldOut)])).ShouldBe(422, "order.item_unavailable");
        await cashier.Post(Orders, Order([Line(latte)], "NOPE")).ShouldBe(404, "not_found");

        customerService.Calls.Should().Be(1);
        (await f.As(AicosRoles.BranchManager, branch).GetFromJsonAsync<JsonElement>(Orders)).GetArrayLength().Should().Be(0);
    }

    [Fact(DisplayName = "TC-041 a takeaway order with a wrong slot is refused")]
    public async Task Tc041()
    {
        using var r = new OrderingRig();
        var admin = r.F.As(AicosRoles.BrandAdmin);
        (await admin.Put($"{Orders}/pickup-slots", new { branchId = r.B1, slotMinutes = 15, capacityPerSlot = 1, cutoffMinutes = 15, advanceDays = 1 }))
            .IsSuccessStatusCode.Should().BeTrue();
        object Pickup(DateTime? slot) => new { branchId = r.B1, slotStartUtc = slot, items = new[] { new { productId = r.Latte, quantity = 1 } } };
        var url = $"{Orders}/pickup";

        await r.Customer.Post(url, Pickup(null)).FieldError("SlotStartUtc");
        await r.Customer.Post(url, Pickup(Slot(11).AddMinutes(5))).ShouldBe(422, "pickup.invalid_slot");
        await r.Customer.Post(url, Pickup(Slot(10).AddMinutes(15))).ShouldBe(422, "pickup.slot_locked");
        await r.Customer.Post(url, Pickup(Slot(11).AddDays(2))).ShouldBe(422, "pickup.too_far_ahead");
        (await r.OrderCountAsync()).Should().Be(0);

        await r.Customer.Post(url, Pickup(Slot(11))).ShouldBe(201);
        await r.OtherCustomer.Post(url, Pickup(Slot(11))).ShouldBe(409, "pickup.slot_full");
        (await r.OrderCountAsync()).Should().Be(1);
    }

    [Fact(DisplayName = "TC-089 a table session closes when empty and stays open while unpaid (session billing off)")]
    public async Task Tc089()
    {
        using var r = new OrderingRig();
        var empty = r.Tables.Add(r.Tenant, r.B1, "A1");
        var used = r.Tables.Add(r.Tenant, r.B1, "A2");
        var first = await (await r.Anonymous.Post($"{Qr}/scan", new { qrToken = empty })).Body();
        var second = await (await r.Anonymous.Post($"{Qr}/scan", new { qrToken = used })).Body();
        var phone = r.F.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Table-Session", second.Str("sessionToken"));
        await phone.PostOk($"{Qr}/cart/items", new { productId = r.Latte, quantity = 1 });
        await phone.Post($"{Qr}/checkout", new { }).ShouldBe(201);
        var emptyId = first.GetProperty("sessionId").GetGuid();
        var usedId = second.GetProperty("sessionId").GetGuid();

        await r.Cashier.Post($"{Qr}/sessions/{emptyId}/close", new { }).ShouldBe(204);
        await r.Cashier.Post($"{Qr}/sessions/{emptyId}/close", new { }).ShouldBe(204);
        await r.Cashier.Post($"{Qr}/sessions/{usedId}/close", new { }).ShouldBe(409, "qr.session_unsettled");

        var open = await r.Cashier.GetFromJsonAsync<JsonElement>($"{Qr}/sessions");
        open.GetArrayLength().Should().Be(1);
        open[0].GetProperty("due").GetDecimal().Should().Be(45_000);
        await phone.PostOk($"{Qr}/cart/items", new { productId = r.Latte, quantity = 1 });
    }
}
