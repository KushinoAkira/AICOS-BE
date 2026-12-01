using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.Contracts.Events;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AICOS.Services.IntegrationTests;

/// <summary>
/// Gate B decision B1-a: with the switch <c>QrOrdering:GuestBillLater</c> on, an order a guest places from the table QR code goes to the bar at once
/// (it is not <c>PayFirst</c>) and is paid with the session bill. With the switch off (the default) nothing changes: <see cref="QrOrderTests"/> keeps
/// proving that such an order waits for payment. HTTP contract tests on EF InMemory with fake service clients.
/// </summary>
public sealed class QrGuestBillLaterTests : IDisposable
{
    private const string Qr = "/api/v1/orders/qr";
    private readonly FakeMenu _menu = new();
    private readonly FakeTableQr _tables = new();
    private readonly ServiceFactory<OrderingService, OrderingDbContext> _f;
    private readonly Guid _tenant = ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId;
    private readonly Guid _branch;
    private readonly Guid _cake;

    public QrGuestBillLaterTests()
    {
        _f = new ServiceFactory<OrderingService, OrderingDbContext>(
            services =>
            {
                services.RemoveAll<IMenuCatalogClient>();
                services.AddSingleton<IMenuCatalogClient>(_menu);
                services.RemoveAll<ITableQrClient>();
                services.AddSingleton<ITableQrClient>(_tables);
                services.RemoveAll<IVoucherClient>();
                services.AddSingleton<IVoucherClient>(new FakeVouchers());
            },
            settings: new Dictionary<string, string?> { ["QrOrdering:GuestBillLater"] = "true" });
        _branch = _f.Branches.Add(_tenant, name: "Quận 1");
        _cake = _menu.Add(_branch, "Bánh", 30_000);
    }

    public void Dispose() => _f.Dispose();

    private async Task<HttpClient> PhoneAtAsync(string tableCode)
    {
        using var anonymous = _f.CreateClient();
        var scan = await anonymous.PostOk($"{Qr}/scan", new { qrToken = _tables.Add(_tenant, _branch, tableCode) });
        var phone = _f.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Table-Session", scan.GetProperty("sessionToken").GetString());
        return phone;
    }

    [Fact]
    public async Task The_switch_is_reported_by_the_capabilities()
    {
        using var anonymous = _f.CreateClient();
        (await anonymous.GetFromJsonAsync<JsonElement>($"{Qr}/capabilities")).GetProperty("guestBillLater").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_guest_order_goes_to_the_bar_at_once_and_is_marked_as_paid_later()
    {
        var phone = await PhoneAtAsync("BL1");
        (await phone.Post($"{Qr}/cart/items", new { productId = _cake, quantity = 1 })).EnsureSuccessStatusCode();

        var response = await phone.Post($"{Qr}/checkout", new { });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await response.Body()).Id();

        _f.Events.Published.OfType<OrderCreatedIntegrationEvent>().Single().PayFirst.Should().BeFalse("the bar makes it without waiting for payment");
        using var scope = _f.Services.CreateScope();
        var order = await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().Orders.SingleAsync(o => o.Id == id);
        order.GuestBillLater.Should().BeTrue();
        order.PayFirst.Should().BeFalse();
        order.CashierId.Should().BeNull("the guest is never given a cashier identity");
        order.TableSessionId.Should().NotBeNull("it still belongs to the table session bill");
        order.PaymentStatus.Should().Be(PaymentStatus.Unpaid);
    }

    [Fact]
    public async Task A_replayed_checkout_is_still_one_order_with_the_switch_on()
    {
        var phone = await PhoneAtAsync("BL2");
        (await phone.Post($"{Qr}/cart/items", new { productId = _cake, quantity = 1 })).EnsureSuccessStatusCode();
        HttpRequestMessage Request()
        {
            var r = new HttpRequestMessage(HttpMethod.Post, $"{Qr}/checkout") { Content = JsonContent.Create(new { }) };
            r.Headers.Add("Idempotency-Key", "bill-later-0001");
            return r;
        }

        var first = await phone.SendAsync(Request());
        var again = await phone.SendAsync(Request());
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await again.Body()).Id().Should().Be((await first.Body()).Id());
        _f.Events.Published.OfType<OrderCreatedIntegrationEvent>().Should().ContainSingle();
    }

    [Fact]
    public void Only_a_table_session_order_without_a_cashier_can_be_marked()
    {
        var session = Guid.NewGuid();
        var table = Guid.NewGuid();
        var guest = new Order(_tenant, _branch, OrderType.DineIn, DateTime.UtcNow, tableId: table, tableNumber: "T1");
        guest.PayFirst.Should().BeFalse("without a table session it is not a table order at all");
        guest.AttachToTableSession(session);
        guest.PayFirst.Should().BeTrue();
        guest.MarkGuestBillLater();
        guest.PayFirst.Should().BeFalse();

        var counter = new Order(_tenant, _branch, OrderType.DineIn, DateTime.UtcNow, cashierId: Guid.NewGuid(), tableId: table, tableNumber: "T1");
        counter.AttachToTableSession(session);
        var mark = () => counter.MarkGuestBillLater();
        mark.Should().Throw<AICOS.BuildingBlocks.Exceptions.ConflictException>().Which.ErrorCode.Should().Be("order.not_guest_table_order");

        var takeaway = new Order(_tenant, _branch, OrderType.Takeaway, DateTime.UtcNow);
        var markTakeaway = () => takeaway.MarkGuestBillLater();
        markTakeaway.Should().Throw<AICOS.BuildingBlocks.Exceptions.ConflictException>();
    }
}
