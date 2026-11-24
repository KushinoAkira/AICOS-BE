using System.Net;
using System.Net.Http.Json;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

// HTTP TestServer + EF InMemory; Identity and service transports are explicit doubles. Not PostgreSQL/Gateway E2E.
public sealed class SessionNoChargeCloseTests : IAsyncLifetime
{
    private readonly SessionBillHarness _h = new() { EnableSafeCancellation = true, EnableNoChargeClose = true, DiscountActor = new DiscountActorDouble() };
    private Guid _first, _second;
    public async Task InitializeAsync() { await _h.InitializeAsync(); _first = await _h.RoundAsync(); _second = await _h.RoundAsync(); }
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }
    private string Url => $"/api/v1/orders/qr/sessions/{_h.Session}/no-charge-close";
    private async Task CancelAsync(Guid order, string key)
    {
        var view = (await SafeOrderCancellationTests.Read(_h, order))!;
        (await SafeOrderCancellationTests.Cancel(_h, order, view, key)).EnsureSuccessStatusCode();
    }
    private Task<NoChargeCloseView?> ViewAsync() => _h.OrderCashier.GetFromJsonAsync<NoChargeCloseView>(Url);
    private Task<HttpResponseMessage> CloseAsync(string? reason = "Khách đổi ý, hủy hết") =>
        _h.OrderCashier.PostAsJsonAsync(Url, new NoChargeCloseRequest(reason));
    private async Task<TableSession> SessionAsync()
    {
        using var scope = _h.Ordering.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().TableSessions.AsNoTracking().SingleAsync(x => x.Id == _h.Session);
    }

    [Fact]
    public async Task Every_round_cancelled_and_no_money_closes_the_session_without_creating_money()
    {
        await CancelAsync(_first, "cancel-1"); await CancelAsync(_second, "cancel-2");
        var view = (await ViewAsync())!; view.Eligible.Should().BeTrue(); view.Reasons.Should().BeEmpty();
        (await CloseAsync()).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var session = await SessionAsync(); session.IsOpen.Should().BeFalse(); session.CloseReason.Should().Be(TableSessionCloseReason.Staff);
        using var payments = _h.Payments.Services.CreateScope(); var db = payments.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        (await db.SessionBills.CountAsync()).Should().Be(0); (await db.Payments.CountAsync()).Should().Be(0); (await db.BillAttempts.CountAsync()).Should().Be(0);
        (await CloseAsync()).StatusCode.Should().Be(HttpStatusCode.NoContent); // replay is a no-op
    }

    [Fact]
    public async Task A_live_round_blocks_closing()
    {
        await CancelAsync(_first, "cancel-1");
        var view = (await ViewAsync())!; view.Eligible.Should().BeFalse(); view.Reasons.Should().Contain("session.has_live_orders");
        await CloseAsync().ShouldBe(409, "session.has_live_orders");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task An_existing_bill_in_Payments_blocks_closing()
    {
        await CancelAsync(_first, "cancel-1"); await CancelAsync(_second, "cancel-2");
        // Abnormal leftover (e.g. an older flow): Ordering has no checkout fence but Payments still holds a Bill row.
        using (var scope = _h.Payments.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            payments.SessionBills.Add(new AICOS.Payments.Api.Features.SessionBilling.SessionBill
            { Id = Guid.NewGuid(), TenantId = _h.Tenant, BranchId = _h.Branch, SessionId = _h.Session, Fingerprint = new string('a', 64),
              QuoteJson = "{}", Total = 1000, CreatedByUserId = _h.CashierId, CreatedAtUtc = DateTime.UtcNow });
            await payments.SaveChangesAsync();
        }
        var view = (await ViewAsync())!; view.Eligible.Should().BeFalse(); view.Reasons.Should().Contain("billing.bill_exists");
        await CloseAsync().ShouldBe(409, "billing.bill_exists");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Payments_unreachable_fails_closed()
    {
        await CancelAsync(_first, "cancel-1"); await CancelAsync(_second, "cancel-2");
        _h.PaymentsUnreachable = true;
        var view = (await ViewAsync())!; view.Eligible.Should().BeFalse(); view.Reasons.Should().Contain("payments.unavailable");
        await CloseAsync().ShouldBe(409, "payments.unavailable");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task A_pending_cancellation_blocks_closing()
    {
        _h.KitchenOffline = true;
        var view = (await SafeOrderCancellationTests.Read(_h, _first))!;
        (await SafeOrderCancellationTests.Cancel(_h, _first, view, "cancel-offline")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var result = (await ViewAsync())!; result.Eligible.Should().BeFalse(); result.Reasons.Should().Contain("order.cancel_pending");
        await CloseAsync().ShouldBe(409);
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("abc")]
    public async Task A_reason_of_five_to_250_characters_is_required(string? reason)
    {
        await CancelAsync(_first, "cancel-1"); await CancelAsync(_second, "cancel-2");
        (await CloseAsync(reason)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Feature_is_off_unless_the_flag_is_enabled()
    {
        using var off = new SessionBillHarness { EnableSafeCancellation = true, DiscountActor = new DiscountActorDouble() };
        await off.InitializeAsync(); await off.RoundAsync();
        (await off.OrderCashier.GetAsync($"/api/v1/orders/qr/sessions/{off.Session}/no-charge-close")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
