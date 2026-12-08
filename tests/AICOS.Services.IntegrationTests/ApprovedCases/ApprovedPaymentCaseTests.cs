using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.Payments.Api.Features.CashierShifts;
using AICOS.Payments.Api.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

internal sealed class SwitchableCashActor
{
    public bool PasswordSetByAdmin { get; set; }
}

internal sealed class SwitchableCashVerifier(SwitchableCashActor state) : ICashActorVerifier
{
    public async Task EnsureAsync(ICurrentUser user, CancellationToken ct)
    {
        if (!state.PasswordSetByAdmin) return;
        using var http = new HttpClient(new Me(user)) { BaseAddress = new Uri("http://identity.test") };
        await new HttpCashActorVerifier(http).EnsureAsync(user, ct);
    }

    private sealed class Me(ICurrentUser user) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id = user.UserId, tenantId = user.TenantId, branchId = user.BranchId, role = "Cashier", status = "Active", mustChangePassword = true }),
            });
    }
}

/// <summary>Approved payment test cases TC-033, TC-045 to TC-048 and TC-085 to TC-088. One method per test case ID.</summary>
public sealed class ApprovedPaymentCaseTests : PaymentTestBase
{
    private static readonly SwitchableCashActor Actor = new();

    public ApprovedPaymentCaseTests() : base(services =>
    {
        services.AddSingleton(Actor);
        services.RemoveAll<ICashActorVerifier>();
        services.AddScoped<ICashActorVerifier, SwitchableCashVerifier>();
    })
    {
        Actor.PasswordSetByAdmin = false;
    }

    private async Task<JsonElement> ReadAsync(Guid id) => await GetAsync(Customer, $"{Tx}/{id}");

    private async Task<string> StatusAsync(Guid id) => (await ReadAsync(id)).Str("status");

    private async Task<string> OutcomeAsync(string eventId, JsonElement payment, string status, decimal amount)
    {
        var response = await WebhookAsync("Mock", eventId, payment.Str("transactionRef"), status, amount);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Body()).Str("outcome");
    }

    private async Task NoPaymentFor(Guid order) =>
        (await GetAsync(Admin, $"{Tx}?orderId={order}")).GetArrayLength().Should().Be(0);

    [Fact(DisplayName = "TC-033 a token without tenant or with a broken signature is refused")]
    public async Task Tc033()
    {
        var payment = await PayOnlineAsync(amount: 70_000);

        await Super.GetAsync($"{Tx}/{payment.Id()}").ShouldBe(403, "tenant.required");

        var token = Cashier1.DefaultRequestHeaders.Authorization!.Parameter!;
        var parts = token.Split('.');
        var signature = (parts[2][0] == 'A' ? "B" : "A") + parts[2][1..];
        var tampered = F.CreateClient();
        tampered.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"{parts[0]}.{parts[1]}.{signature}");
        var response = await tampered.GetAsync($"{Tx}/{payment.Id()}");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(payment.Str("transactionRef"));
    }

    [Fact(DisplayName = "TC-045 cash with an invalid amount or order is refused")]
    public async Task Tc045()
    {
        var order = Guid.NewGuid();
        var voided = Guid.NewGuid();
        Orders.Set(order, B1, 45_000);
        Orders.Set(voided, B1, 45_000, status: "Cancelled");

        await Cashier1.Post($"{Tx}/cash", new { orderId = order, amount = 45_000, amountTendered = 44_999 }).FieldError("AmountTendered");
        await Cashier1.Post($"{Tx}/cash", new { orderId = order, amount = 45_000.5m }).ShouldBe(400);
        await Cashier1.Post($"{Tx}/cash", new { orderId = order, amount = 40_000 }).ShouldBe(422, "payment.amount_mismatch");
        await Cashier1.Post($"{Tx}/cash", new { orderId = voided, amount = 45_000 }).ShouldBe(422, "payment.order_cancelled");

        await NoPaymentFor(order);
        await NoPaymentFor(voided);
        F.Events.Published.OfType<PaymentSucceededEvent>().Should().BeEmpty();
    }

    [Fact(DisplayName = "TC-046 only counter staff of the branch take cash")]
    public async Task Tc046()
    {
        var order = Guid.NewGuid();
        Orders.Set(order, B1, 45_000);

        await Customer.Post($"{Tx}/cash", new { orderId = order, amount = 45_000 }).ShouldBe(403);
        await Cashier1.Post($"{Tx}/cash", new { orderId = order, amount = 45_000, branchId = B2 }).ShouldBe(403, "branch.forbidden");
        Actor.PasswordSetByAdmin = true;
        await Cashier1.Post($"{Tx}/cash", new { orderId = order, amount = 45_000 }).ShouldBe(403, "cashier.password_change_required");

        await NoPaymentFor(order);
    }

    [Fact(DisplayName = "TC-047 a malformed or wrong-amount callback is not applied")]
    public async Task Tc047()
    {
        var payment = await PayOnlineAsync(amount: 70_000);
        var reference = payment.Str("transactionRef");

        await F.CreateClient().Post($"{Hooks}/Mock", new { transactionRef = reference, status = "success", amount = 70_000 }).FieldError("EventId");
        await WebhookAsync("Mock", "e-status", reference, "paid", 70_000).FieldError("Status");
        await WebhookAsync("Mock", "e-zero", reference, "success", 0).FieldError("Amount");
        await WebhookAsync("Nope", "e-provider", reference, "success", 70_000).ShouldBe(404);
        (await OutcomeAsync("e-wrong", payment, "success", 60_000)).Should().Be("amount_mismatch");

        (await StatusAsync(payment.Id())).Should().Be("Pending");
    }

    [Fact(DisplayName = "TC-048 a callback without a valid signature is refused")]
    public async Task Tc048()
    {
        var payment = await PayOnlineAsync(amount: 70_000);
        var reference = payment.Str("transactionRef");

        await F.CreateClient().Post($"{Hooks}/Mock", new { eventId = "s1", transactionRef = reference, status = "success", amount = 70_000 }).ShouldBe(401, "webhook.invalid_signature");
        await WebhookAsync("Mock", "s2", reference, "success", 70_000, signature: new string('0', 64)).ShouldBe(401, "webhook.invalid_signature");
        await WebhookAsync("Mock", "s3", reference, "success", 70_000, secret: "another-secret").ShouldBe(401, "webhook.invalid_signature");

        (await StatusAsync(payment.Id())).Should().Be("Pending");
        F.Events.Published.OfType<PaymentSucceededEvent>().Should().BeEmpty();
    }

    [Fact(DisplayName = "TC-085 payment Pending to Succeeded")]
    public async Task Tc085()
    {
        var payment = await PayOnlineAsync(amount: 70_000);

        (await OutcomeAsync("ok-1", payment, "success", 70_000)).Should().Be("applied");
        var paid = await ReadAsync(payment.Id());
        paid.Str("status").Should().Be("Succeeded");
        paid.GetProperty("paidAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        var replay = await (await WebhookAsync("Mock", "ok-1", payment.Str("transactionRef"), "success", 70_000)).Body();
        replay.GetProperty("duplicate").GetBoolean().Should().BeTrue();
        (await OutcomeAsync("ok-2", payment, "success", 70_000)).Should().Be("ignored_final");

        F.Events.Published.OfType<PaymentSucceededEvent>().Should().ContainSingle();
    }

    [Fact(DisplayName = "TC-086 payment Pending to Failed, a paid payment is not overwritten")]
    public async Task Tc086()
    {
        var pending = await PayOnlineAsync(amount: 70_000);
        var succeeded = await PaidOnlineAsync(80_000);

        (await OutcomeAsync("f-1", pending, "failed", 70_000)).Should().Be("applied");
        (await StatusAsync(pending.Id())).Should().Be("Failed");
        (await OutcomeAsync("f-2", succeeded, "failed", 80_000)).Should().Be("ignored_final");
        (await StatusAsync(succeeded.Id())).Should().Be("Succeeded");

        F.Events.Published.OfType<PaymentFailedEvent>().Should().ContainSingle();
    }

    [Fact(DisplayName = "TC-087 payment Pending to Expired, a paid payment does not expire")]
    public async Task Tc087()
    {
        var pending = await PayOnlineAsync(amount: 70_000);
        var succeeded = await PaidOnlineAsync(80_000);
        F.Clock.Now = F.Clock.Now.AddHours(2);

        (await StatusAsync(pending.Id())).Should().Be("Expired");
        (await StatusAsync(succeeded.Id())).Should().Be("Succeeded");
        await F.As(AicosRoles.Customer).GetAsync($"{Tx}/{pending.Id()}").ShouldBe(404);
        using (var scope = F.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<PaymentProcessor>().ExpireDueAsync(CancellationToken.None)).Should().Be(0);
        }
        await Customer.Post($"{Tx}/{pending.Id()}/cancel", new { }).ShouldBe(422, "payment.not_pending");
    }

    [Fact(DisplayName = "TC-088 payment Succeeded to PartiallyRefunded to Refunded")]
    public async Task Tc088()
    {
        var payment = await PaidOnlineAsync(100_000);
        var url = $"{Tx}/{payment.Id()}/refunds";

        var first = await Cashier1.PostOk(url, new { kind = "Exception", amount = 40_000, reason = "part" });
        if (first.Str("status") == "PendingApproval")
        {
            await Cashier1.Post($"{Refunds}/{first.Id()}/approve", new { }).ShouldBe(403);
            await Manager1.PostOk($"{Refunds}/{first.Id()}/approve", new { });
        }
        (await StatusAsync(payment.Id())).Should().Be("PartiallyRefunded");

        var rest = await Cashier1.PostOk(url, new { kind = "Exception", amount = 60_000, reason = "rest" });
        if (rest.Str("status") == "PendingApproval") await Manager1.PostOk($"{Refunds}/{rest.Id()}/approve", new { });
        var refunded = await ReadAsync(payment.Id());
        (refunded.Str("status"), refunded.GetProperty("refundedAmount").GetDecimal()).Should().Be(("Refunded", 100_000m));

        await Cashier1.Post(url, new { kind = "Exception", amount = 1_000, reason = "more" }).ShouldBe(422, "refund.nothing_to_refund");
        var pending = await PayOnlineAsync(amount: 10_000);
        await Cashier1.Post($"{Tx}/{pending.Id()}/refunds", new { kind = "Exception", amount = 1_000, reason = "x" }).ShouldBe(422, "payment.not_refundable");
        await Manager1.Post($"{Refunds}/{first.Id()}/approve", new { }).ShouldBe(422, "refund.not_pending");
    }
}
