using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Persistence;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

// A session whose rounds were all paid on their own (online on the phone) never opens a bill; staff can still end it.
public sealed class SessionPaidOnlineCloseTests : IAsyncLifetime
{
    private readonly SessionBillHarness _h = new();
    private Guid _round;
    public async Task InitializeAsync() { await _h.InitializeAsync(); _round = await _h.RoundAsync(); }
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }
    private string Base => $"/api/v1/orders/qr/sessions/{_h.Session}";

    // The guest paid this round online: the order is marked paid and Payments holds the payment, but no bill exists.
    private async Task PayOnlineAsync(bool recordPayment = true)
    {
        var paymentId = Guid.NewGuid();
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            var order = await db.Orders.SingleAsync(o => o.Id == _round);
            order.MarkAsPaid(PaymentMethod.BankTransfer, "PayOS", paymentId, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        if (!recordPayment) return;
        using var payments = _h.Payments.Services.CreateScope();
        var pay = payments.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        pay.Payments.Add(new AICOS.Payments.Api.Domain.Payment(_h.Tenant, _h.Branch, _round, 50000, "Transfer", "online"));
        await pay.SaveChangesAsync();
    }
    private async Task<(bool CanClose, string[] Reasons)> EligibilityAsync()
    {
        var json = await _h.OrderCashier.GetFromJsonAsync<JsonElement>(Base + "/close-eligibility");
        return (json.GetProperty("canClose").GetBoolean(), json.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!).ToArray());
    }
    private Task<HttpResponseMessage> CloseAsync() => _h.OrderCashier.PostAsJsonAsync(Base + "/close", new { });
    private async Task<TableSession> SessionAsync()
    {
        using var scope = _h.Ordering.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().TableSessions.AsNoTracking().SingleAsync(x => x.Id == _h.Session);
    }

    [Fact]
    public async Task Rounds_paid_online_and_served_close_without_a_bill()
    {
        await _h.ServeAsync(_round); await PayOnlineAsync();
        var view = await EligibilityAsync(); view.CanClose.Should().BeTrue(); view.Reasons.Should().BeEmpty();
        (await CloseAsync()).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var session = await SessionAsync(); session.IsOpen.Should().BeFalse(); session.CloseReason.Should().Be(TableSessionCloseReason.Staff);
        using var payments = _h.Payments.Services.CreateScope(); var db = payments.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        (await db.SessionBills.CountAsync()).Should().Be(0);
        (await CloseAsync()).StatusCode.Should().Be(HttpStatusCode.NoContent); // replay is a no-op
    }

    [Fact]
    public async Task A_paid_round_that_was_not_served_yet_blocks_closing()
    {
        await PayOnlineAsync();
        var view = await EligibilityAsync(); view.CanClose.Should().BeFalse(); view.Reasons.Should().Contain("qr.session_unserved");
        await CloseAsync().ShouldBe(409);
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task An_unpaid_round_still_needs_its_bill()
    {
        await _h.ServeAsync(_round);
        var view = await EligibilityAsync(); view.CanClose.Should().BeFalse(); view.Reasons.Should().Contain("billing.not_settled");
        await CloseAsync().ShouldBe(409, "billing.not_settled");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task A_paid_round_without_a_payment_in_Payments_blocks_closing()
    {
        await _h.ServeAsync(_round); await PayOnlineAsync(recordPayment: false);
        var view = await EligibilityAsync(); view.CanClose.Should().BeFalse(); view.Reasons.Should().Contain("billing.not_settled");
        await CloseAsync().ShouldBe(409, "billing.not_settled");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task A_bill_held_by_Payments_blocks_this_shortcut()
    {
        await _h.ServeAsync(_round); await PayOnlineAsync();
        using (var scope = _h.Payments.Services.CreateScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            payments.SessionBills.Add(new AICOS.Payments.Api.Features.SessionBilling.SessionBill
            { Id = Guid.NewGuid(), TenantId = _h.Tenant, BranchId = _h.Branch, SessionId = _h.Session, Fingerprint = new string('a', 64),
              QuoteJson = "{}", Total = 1000, CreatedByUserId = _h.CashierId, CreatedAtUtc = DateTime.UtcNow });
            await payments.SaveChangesAsync();
        }
        var view = await EligibilityAsync(); view.CanClose.Should().BeFalse(); view.Reasons.Should().Contain("billing.not_settled");
        await CloseAsync().ShouldBe(409, "billing.not_settled");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Payments_unreachable_fails_closed()
    {
        await _h.ServeAsync(_round); await PayOnlineAsync();
        _h.PaymentsUnreachable = true;
        var view = await EligibilityAsync(); view.CanClose.Should().BeFalse();
        await CloseAsync().ShouldBe(409, "billing.not_settled");
        (await SessionAsync()).IsOpen.Should().BeTrue();
    }
}
