using System.Net.Http.Json;
using AICOS.Contracts.Events;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Payments.Api.Features.SessionBilling;
using AICOS.Payments.Api;
using AICOS.Payments.Api.Infrastructure;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

/// <summary>The VietQR payload validator: it must accept only the exact dynamic QR payOS would return for this request.</summary>
public sealed class PayOsBankQrValidatorTests
{
    private const string Description = "AICOS1234";
    private const long Amount = 100000;
    private static bool Valid(string? payload, long amount = Amount, string? account = PayOsBillFixture.Account, string? bin = PayOsBillFixture.Bin,
        string description = Description) => PayOsBankQr.TryValidate(payload, amount, account, bin, description, out _);
    private static string Reason(string? payload, long amount = Amount, string? account = PayOsBillFixture.Account, string? bin = PayOsBillFixture.Bin)
    {
        PayOsBankQr.TryValidate(payload, amount, account, bin, Description, out var reason); return reason;
    }
    private static string Good() => PayOsBillFixture.BuildQr(Description, Amount);
    private static string Resign(string withoutCrc) => withoutCrc + PayOsBankQr.Crc(withoutCrc);

    [Theory]
    [InlineData("VQRQAFRHM4454", true)]
    [InlineData("VQ12345678", true)]
    [InlineData("vqrqafrhm4454", false)]
    [InlineData("VQ-12345678", false)]
    [InlineData("VQ1", false)]
    [InlineData("9999999999", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Virtual_account_shape_is_strict(string? value, bool expected) => PayOs.IsVirtualAccount(value).Should().Be(expected);

    [Fact]
    public void Channel_account_is_the_pinned_one_or_a_payos_virtual_account()
    {
        PayOs.IsChannelAccount(PayOsBillFixture.Account, PayOsBillFixture.Account).Should().BeTrue();
        PayOs.IsChannelAccount("VQRQAFRHM4454", PayOsBillFixture.Account).Should().BeTrue();
        PayOs.IsChannelAccount("9999999999", PayOsBillFixture.Account).Should().BeFalse();
        PayOs.IsChannelAccount(null, PayOsBillFixture.Account).Should().BeFalse();
    }

    [Fact]
    public void Crc_matches_the_published_check_value() => PayOsBankQr.Crc("123456789").Should().Be("29B1");

    [Fact]
    public void A_dynamic_qr_for_this_request_is_accepted() { Valid(Good()).Should().BeTrue(); Valid(Good(), bin: null).Should().BeTrue(); }

    [Fact]
    public void Bad_crc_is_rejected()
    {
        var qr = Good(); var broken = qr[..^1] + (qr[^1] == '0' ? '1' : '0');
        Valid(broken).Should().BeFalse(); Reason(broken).Should().Be("crc");
    }

    [Fact]
    public void Every_field_that_binds_the_money_is_checked()
    {
        Valid(Good(), amount: Amount + 1).Should().BeFalse(); Reason(Good(), amount: Amount + 1).Should().Be("amount");
        Valid(Good(), account: "9999999999").Should().BeFalse(); Reason(Good(), account: "9999999999").Should().Be("account");
        Valid(Good(), bin: "970436").Should().BeFalse(); Reason(Good(), bin: "970436").Should().Be("bin");
        Valid(Good(), description: "AICOS0000").Should().BeFalse();
        Valid(PayOsBillFixture.BuildQr(Description, Amount, account: "9999999999")).Should().BeFalse();
        Valid(PayOsBillFixture.BuildQr(Description, Amount, guid: "A000000000")).Should().BeFalse();
        Valid(PayOsBillFixture.BuildQr(Description, Amount, service: "QRIBFTTC")).Should().BeFalse();
        Valid(Good(), account: null).Should().BeFalse(); Valid(Good(), account: " ").Should().BeFalse();
    }

    [Fact]
    public void A_static_or_incomplete_qr_is_rejected()
    {
        var body = Good()[..^8];
        Valid(Resign(body.Replace("010212", "010211"))).Should().BeFalse();                       // static initiation: the customer would type the amount
        Valid(Resign(body.Replace("5802VN", "5802US"))).Should().BeFalse();
        Valid(Resign(body.Replace("5303704", "5303840"))).Should().BeFalse();
        var noContent = body[..body.IndexOf("62", body.IndexOf("5802VN", StringComparison.Ordinal), StringComparison.Ordinal)];
        Valid(Resign(noContent)).Should().BeFalse();
    }

    [Fact]
    public void Duplicate_tags_trailing_bytes_and_overlong_values_are_rejected()
    {
        var body = Good()[..^8];
        Valid(Resign(body + "5802VN")).Should().BeFalse();                                       // a tag that appears twice
        Valid(Resign(body.Replace("5802VN", "5802V"))).Should().BeFalse();                       // value shorter than its length says
        Valid(Good() + "0").Should().BeFalse();                                                  // trailing bytes after the CRC
        Valid(Resign(body + "99" + "05" + "abc")).Should().BeFalse();                            // field longer than what is left
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://pay.payos.vn/web/link1")]
    [InlineData("short")]
    public void Missing_or_non_qr_text_is_rejected(string? payload) => Valid(payload).Should().BeFalse();

    [Fact]
    public void Non_ascii_or_oversized_payloads_are_rejected()
    {
        Valid(Good().Replace("QRIBFTTA", "QRIBFTTÀ")).Should().BeFalse();
        Valid(Resign(Good()[..^8] + "99" + "99" + new string('x', 99))).Should().BeFalse();
        Valid(new string('0', PayOsBankQr.MaxLength + 1)).Should().BeFalse();
    }
}

public sealed class PayOsBillBankQrTests : IAsyncLifetime
{
    private readonly PayOsBillFixture _f = new();
    private static string FlipLast(string qr) => qr[..^1] + (qr[^1] == '0' ? '1' : '0');
    public Task InitializeAsync() => _f.InitializeAsync();
    public Task DisposeAsync() { _f.Dispose(); return Task.CompletedTask; }

    [Fact]
    public async Task Bill_shows_the_verified_bank_qr_beside_the_unchanged_checkout_link_and_keeps_it_across_reads()
    {
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount);
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync(); var again = await _f.H.BillAsync();
        bill.Payment!.CheckoutUrl.Should().StartWith("https://pay.payos.vn/web/link");
        bill.Payment.BankQrFormat.Should().Be("VietQR-EMV");
        bill.Payment.ExpiresAtUtc.Should().NotBeNull(); bill.Payment.ExpiresAtUtc!.Value.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(PayOs.DefaultLinkMinutes), TimeSpan.FromMinutes(2));
        PayOsBankQr.TryValidate(bill.Payment.BankQrPayload, (long)bill.Quote.Total, PayOsBillFixture.Account, PayOsBillFixture.Bin,
            PayOs.Description(bill.Payment.TransactionRef), out _).Should().BeTrue();
        again.Payment!.BankQrPayload.Should().Be(bill.Payment.BankQrPayload);
        (await _f.CreateAsync(bill)).EnsureSuccessStatusCode();                                   // a retry reuses the stored attempt
        _f.Api.Calls.Count(x => x.Method == HttpMethod.Post).Should().Be(1);
        (await _f.H.BillAsync()).Payment!.BankQrPayload.Should().Be(bill.Payment.BankQrPayload);
    }

    [Fact]
    public async Task Bill_accepts_a_payos_virtual_account_and_its_bank_qr_and_a_receipt_to_it_is_paid()
    {
        const string va = "VQRQAFRHM4454";
        _f.CreateAccount = va;
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount, account: va);
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync();
        bill.Payment!.CheckoutUrl.Should().NotBeNull();
        bill.Payment.BankQrPayload.Should().Contain(va);
        (await _f.HookAsync(_f.Receipt(bill, account: va))).EnsureSuccessStatusCode();
        var paid = await _f.H.BillAsync(); paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
    }

    [Fact]
    public async Task Bill_still_rejects_a_create_response_for_some_other_real_account()
    {
        _f.CreateAccount = "9999999999";
        var draft = await _f.H.BillAsync(); await _f.CreateAsync(draft).ShouldBe(503);
        (await _f.H.BillAsync()).Payment!.CheckoutUrl.Should().BeNull();
    }

    [Fact]
    public async Task Bill_without_a_provider_qr_keeps_working_with_the_checkout_link_only()
    {
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync(); bill.Payment!.CheckoutUrl.Should().NotBeNull();
        bill.Payment.BankQrPayload.Should().BeNull(); bill.Payment.BankQrFormat.Should().BeNull();
        bill.Payment.ExpiresAtUtc.Should().BeNull();
    }

    [Theory]
    [InlineData("wrong-amount")]
    [InlineData("wrong-account")]
    [InlineData("bad-crc")]
    [InlineData("checkout-url")]
    public async Task Bill_never_stores_an_unverified_qr_but_keeps_the_checkout_link(string defect)
    {
        _f.BankQr = (description, amount) => defect switch
        {
            "wrong-amount" => PayOsBillFixture.BuildQr(description, amount + 1),
            "wrong-account" => PayOsBillFixture.BuildQr(description, amount, account: "9999999999"),
            "bad-crc" => FlipLast(PayOsBillFixture.BuildQr(description, amount)),
            _ => "https://pay.payos.vn/web/link-as-qr",
        };
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync(); bill.Payment!.CheckoutUrl.Should().NotBeNull(); bill.Payment.BankQrPayload.Should().BeNull();
        using var scope = _f.H.Payments.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().BillAttempts.SingleAsync()).BankQrPayload.Should().BeNull();
    }

    [Fact]
    public async Task Bill_does_not_ask_the_provider_for_a_qr_when_the_staff_switch_is_off()
    {
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount);
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync(); _f.Options.StaffPaymentsEnabled = false;
        (await _f.H.BillAsync()).Payment!.BankQrPayload.Should().Be(bill.Payment!.BankQrPayload, "an existing attempt stays readable until it ends");
    }

    [Fact]
    public async Task Lost_create_ack_never_invents_a_bank_qr_and_never_creates_a_second_provider_link()
    {
        // payOS cannot return the QR again and a second link for the same bill is forbidden: the attempt is recovered by query only.
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount);
        _f.LoseCreateAck = true; var draft = await _f.H.BillAsync(); await _f.CreateAsync(draft).ShouldBe(503);
        var pending = await _f.H.BillAsync(); pending.Payment!.CheckoutUrl.Should().BeNull(); pending.Payment.BankQrPayload.Should().BeNull();
        _f.LoseCreateAck = false; (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        (await _f.H.BillAsync()).Payment!.BankQrPayload.Should().BeNull();
        _f.Api.Calls.Count(x => x.Method == HttpMethod.Post).Should().Be(1);
    }

    [Fact]
    public async Task Paid_or_failed_bill_attempt_never_advertises_a_bank_qr()
    {
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount);
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        var bill = await _f.H.BillAsync(); bill.Payment!.BankQrPayload.Should().NotBeNull();
        _f.QueryState = "CANCELLED"; (await _f.QueryAsync(bill)).EnsureSuccessStatusCode();
        var failed = await _f.H.BillAsync(); failed.Payment!.Status.Should().Be("FAILED");
        failed.Payment.BankQrPayload.Should().BeNull(); failed.Payment.BankQrFormat.Should().BeNull();
        _f.QueryState = "PAID"; (await _f.QueryAsync(failed)).EnsureSuccessStatusCode();
        var paid = await _f.H.BillAsync(); paid.Status.Should().Be("PAID"); paid.Payment!.BankQrPayload.Should().BeNull();
    }

}

public sealed class TakeawayPayOsBankQrTests : PaymentTestBase
{
    private readonly FakePayOsApi _api;
    private Func<string, long, string?>? _qr;
    public TakeawayPayOsBankQrTests() : this(new FakePayOsApi()) { }
    private TakeawayPayOsBankQrTests(FakePayOsApi api) : base(s =>
    {
        s.Configure<PayOsOptions>(o => { o.StaffPaymentsEnabled = true; o.ReceivingAccountNumber = PayOsBillFixture.Account;
            o.MerchantTenantId = ServiceFactory<PaymentsService, PaymentsDbContext>.DefaultTenantId;
            o.ReturnUrl = "https://aicos.example.test/api/v1/payments/payos/return"; o.ResultPageUrl = "https://aicos.example.test/result"; });
        s.AddHttpClient(PayOsGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => api);
    })
    {
        _api = api;
        api.Answer = call =>
        {
            if (call.Method != HttpMethod.Post)
                return new { code = "00", data = new { orderCode = long.Parse(call.Path.Split('/').Last()), amount = 100000, amountPaid = 100000, status = "PAID", id = "query-receipt" } };
            var amount = call.Body!.Value.GetProperty("amount").GetInt64();
            var data = new Dictionary<string, object> { ["orderCode"] = call.Body.Value.GetProperty("orderCode").GetInt64(), ["amount"] = amount,
                ["currency"] = "VND", ["accountNumber"] = PayOsBillFixture.Account, ["checkoutUrl"] = "https://pay.payos.vn/web/takeaway", ["status"] = "PENDING" };
            if (_qr?.Invoke(call.Body.Value.GetProperty("description").GetString()!, amount) is { } qr) { data["bin"] = PayOsBillFixture.Bin; data["qrCode"] = qr; }
            return PayOsBillFixture.Signed(data);
        };
        Super.PostOk(Providers, new { code = "PayOS", displayName = "Isolated payOS", mode = "Sandbox", merchantId = "isolated-client",
            apiKey = "isolated-api-key", secretKey = PayOsBillFixture.Key,
            callbackUrl = "https://aicos.example.test/api/v1/payments/payos/webhook" }).GetAwaiter().GetResult();
        SetProviderEnabledAsync("PayOS", true).GetAwaiter().GetResult();
        Admin.Put(Merchants, new { providerCode = "PayOS", isEnabled = true }).ShouldBe(201).GetAwaiter().GetResult();
    }

    private async Task<(string Path, System.Text.Json.JsonElement Created)> CreateAsync(string key)
    {
        var order = Guid.NewGuid(); Orders.Set(order, B1, 100000); var path = $"/api/v1/payments/staff/takeaway/{order}/payos";
        Cashier1.DefaultRequestHeaders.Add("Idempotency-Key", key);
        return (path, await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 }));
    }

    [Fact]
    public async Task Takeaway_returns_the_verified_bank_qr_additively_and_the_same_one_on_every_read()
    {
        _qr = (d, a) => PayOsBillFixture.BuildQr(d, a);
        var (path, created) = await CreateAsync("takeaway-bankqr-stable-key");
        created.GetProperty("qrPayload").GetString().Should().Be("https://pay.payos.vn/web/takeaway");   // legacy meaning unchanged
        created.GetProperty("bankQrFormat").GetString().Should().Be("VietQR-EMV");
        var qr = created.GetProperty("bankQrPayload").GetString()!;
        PayOsBankQr.TryValidate(qr, 100000, PayOsBillFixture.Account, PayOsBillFixture.Bin,
            PayOs.Description(created.GetProperty("attempt").GetProperty("transactionRef").GetString()!), out _).Should().BeTrue();
        (await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 })).GetProperty("bankQrPayload").GetString().Should().Be(qr);
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("bankQrPayload").GetString().Should().Be(qr);
        _api.Calls.Count(x => x.Method == HttpMethod.Post).Should().Be(1);
    }

    [Fact]
    public async Task Takeaway_without_a_provider_qr_still_offers_only_the_checkout_link()
    {
        _qr = null;
        var (_, created) = await CreateAsync("takeaway-bankqr-absent-key");
        created.GetProperty("qrPayload").GetString().Should().Be("https://pay.payos.vn/web/takeaway");
        created.GetProperty("bankQrPayload").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        created.GetProperty("bankQrFormat").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Theory]
    [InlineData("wrong-amount")]
    [InlineData("wrong-content")]
    [InlineData("checkout-url")]
    public async Task Takeaway_rejects_a_qr_that_does_not_match_the_request_and_never_rebuilds_one(string defect)
    {
        _qr = (description, amount) => defect switch
        {
            "wrong-amount" => PayOsBillFixture.BuildQr(description, amount - 1000),
            "wrong-content" => PayOsBillFixture.BuildQr("AICOS0000", amount),
            _ => "https://pay.payos.vn/web/takeaway",
        };
        var (_, created) = await CreateAsync("takeaway-bankqr-" + defect + "-key");
        created.GetProperty("state").GetString().Should().Be("Pending");
        created.GetProperty("qrPayload").GetString().Should().Be("https://pay.payos.vn/web/takeaway");
        created.GetProperty("bankQrPayload").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Takeaway_hides_the_bank_qr_once_expired_or_confirmed()
    {
        _qr = (d, a) => PayOsBillFixture.BuildQr(d, a);
        var (path, created) = await CreateAsync("takeaway-bankqr-final-key");
        var payment = created.GetProperty("attempt").GetProperty("id").GetGuid();
        using (var scope = F.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var row = await db.Payments.SingleAsync(x => x.Id == payment);
            row.SetCheckout(row.CheckoutUrl, DateTime.UtcNow.AddMinutes(-1), row.BankQrPayload); await db.SaveChangesAsync();
        }
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("bankQrPayload").ValueKind
            .Should().Be(System.Text.Json.JsonValueKind.Null);
        using (var scope = F.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var row = await db.Payments.SingleAsync(x => x.Id == payment);
            row.SetCheckout(row.CheckoutUrl, DateTime.UtcNow.AddMinutes(30), row.BankQrPayload); await db.SaveChangesAsync();
        }
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("bankQrPayload").ValueKind
            .Should().Be(System.Text.Json.JsonValueKind.String);
        var confirmed = await Cashier1.PostOk(path + $"/{payment}/query?branchId={B1}", new { });
        confirmed.GetProperty("state").GetString().Should().Be("Confirmed");
        confirmed.GetProperty("bankQrPayload").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }
}

/// <summary>Staff cancel an unpaid payOS QR so the customer can pay cash: only when payOS itself confirms the link holds no money.</summary>
public sealed class TakeawayPayOsCancelTests : PaymentTestBase
{
    private readonly FakePayOsApi _api;
    private string _status = "PENDING";
    private long _paid, _amount = 100000;
    private bool _cancelAccepted = true, _cancelTakesEffect = true;
    public TakeawayPayOsCancelTests() : this(new FakePayOsApi()) { }
    private TakeawayPayOsCancelTests(FakePayOsApi api) : base(s =>
    {
        s.Configure<PayOsOptions>(o => { o.StaffPaymentsEnabled = true; o.ReceivingAccountNumber = PayOsBillFixture.Account;
            o.MerchantTenantId = ServiceFactory<PaymentsService, PaymentsDbContext>.DefaultTenantId;
            o.ReturnUrl = "https://aicos.example.test/api/v1/payments/payos/return"; o.ResultPageUrl = "https://aicos.example.test/result"; });
        s.AddHttpClient(PayOsGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => api);
    })
    {
        _api = api;
        api.Answer = call =>
        {
            if (call.Method == HttpMethod.Post && call.Path.EndsWith("/cancel"))
            {
                if (_cancelAccepted && _cancelTakesEffect) _status = "CANCELLED";
                return new { code = _cancelAccepted ? "00" : "99", desc = "x", data = new { status = _status } };
            }
            if (call.Method == HttpMethod.Post)
                return PayOsBillFixture.Signed(new Dictionary<string, object> { ["orderCode"] = call.Body!.Value.GetProperty("orderCode").GetInt64(),
                    ["amount"] = call.Body.Value.GetProperty("amount").GetInt64(), ["currency"] = "VND", ["accountNumber"] = PayOsBillFixture.Account,
                    ["checkoutUrl"] = "https://pay.payos.vn/web/cancel-test", ["status"] = "PENDING" });
            return new { code = "00", data = new { orderCode = long.Parse(call.Path.Split('/').Last()), amount = _amount, amountPaid = _paid, status = _status, id = "link-cancel" } };
        };
        Super.PostOk(Providers, new { code = "PayOS", displayName = "Isolated payOS", mode = "Sandbox", merchantId = "isolated-client",
            apiKey = "isolated-api-key", secretKey = PayOsBillFixture.Key,
            callbackUrl = "https://aicos.example.test/api/v1/payments/payos/webhook" }).GetAwaiter().GetResult();
        SetProviderEnabledAsync("PayOS", true).GetAwaiter().GetResult();
        Admin.Put(Merchants, new { providerCode = "PayOS", isEnabled = true }).ShouldBe(201).GetAwaiter().GetResult();
    }

    private async Task<(Guid Order, string Path, Guid Payment)> StartAsync(string key)
    {
        var order = Guid.NewGuid(); Orders.Set(order, B1, 100000); var path = $"/api/v1/payments/staff/takeaway/{order}/payos";
        Cashier1.DefaultRequestHeaders.Add("Idempotency-Key", key);
        var created = await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 });
        return (order, path, created.GetProperty("attempt").GetProperty("id").GetGuid());
    }
    private int CancelCalls => _api.Calls.Count(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/cancel"));

    [Fact]
    public async Task Verified_unpaid_qr_is_cancelled_and_cash_is_then_allowed()
    {
        var (order, path, payment) = await StartAsync("takeaway-cancel-ok-key");
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(409, "payment.online_pending");
        var released = await Cashier1.PostOk(path + $"/{payment}/cancel?branchId={B1}", new { });
        released.GetProperty("state").GetString().Should().Be("Released");
        released.GetProperty("canCreate").GetBoolean().Should().BeTrue();   // nothing holds the order now: a new QR may be made
        released.GetProperty("bankQrPayload").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        released.GetProperty("qrPayload").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        CancelCalls.Should().Be(1);
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(201);   // cash now works
        // Once the order is paid no QR is offered again.
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("canCreate").GetBoolean().Should().BeFalse();
    }

    private int PaymentRequestCalls => _api.Calls.Count(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/payment-requests"));

    [Fact]
    public async Task A_cancelled_qr_can_be_replaced_by_a_new_one_with_its_own_payos_order_code()
    {
        var (order, path, first) = await StartAsync("takeaway-recreate-key");
        await Cashier1.PostOk(path + $"/{first}/cancel?branchId={B1}", new { });
        _status = "PENDING";   // payOS makes a fresh, unpaid link
        var second = await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 });
        second.GetProperty("state").GetString().Should().Be("Pending");
        second.GetProperty("canCreate").GetBoolean().Should().BeFalse();
        var secondId = second.GetProperty("attempt").GetProperty("id").GetGuid();
        secondId.Should().NotBe(first);
        second.GetProperty("qrPayload").GetString().Should().Be("https://pay.payos.vn/web/cancel-test");
        PaymentRequestCalls.Should().Be(2);
        var codes = _api.Calls.Where(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/payment-requests"))
            .Select(c => c.Body!.Value.GetProperty("orderCode").GetInt64()).ToList();
        codes.Distinct().Should().HaveCount(2);   // payOS refuses an order code it has seen
        // Asking again (a lost answer) finds the same QR and calls payOS no more; cash stays held back for it.
        var again = await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 });
        again.GetProperty("attempt").GetProperty("id").GetGuid().Should().Be(secondId);
        PaymentRequestCalls.Should().Be(2);
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(409, "payment.online_pending");
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("attempt").GetProperty("id").GetGuid().Should().Be(secondId);
    }

    [Fact]
    public async Task The_replacement_qr_can_be_cancelled_too_and_then_cash_works()
    {
        var (order, path, first) = await StartAsync("takeaway-recreate-twice-key");
        await Cashier1.PostOk(path + $"/{first}/cancel?branchId={B1}", new { });
        _status = "PENDING";
        var secondId = (await Cashier1.PostOk(path, new { branchId = B1, amount = 100000 })).GetProperty("attempt").GetProperty("id").GetGuid();
        var released = await Cashier1.PostOk(path + $"/{secondId}/cancel?branchId={B1}", new { });
        released.GetProperty("state").GetString().Should().Be("Released");
        released.GetProperty("canCreate").GetBoolean().Should().BeTrue();
        CancelCalls.Should().Be(2);
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(201);
    }

    [Fact]
    public async Task A_new_qr_follows_the_amount_the_order_has_now_and_the_old_amount_is_refused()
    {
        var (order, path, first) = await StartAsync("takeaway-recreate-amount-key");
        await Cashier1.PostOk(path + $"/{first}/cancel?branchId={B1}", new { });
        _status = "PENDING"; _amount = 90000;
        Orders.Set(order, B1, 90000);   // a discount was given after the first QR was cancelled
        await Cashier1.Post(path, new { branchId = B1, amount = 100000 }).ShouldBe(400);
        PaymentRequestCalls.Should().Be(1);
        var second = await Cashier1.PostOk(path, new { branchId = B1, amount = 90000 });
        second.GetProperty("state").GetString().Should().Be("Pending");
        second.GetProperty("attempt").GetProperty("amount").GetDecimal().Should().Be(90000);
        PaymentRequestCalls.Should().Be(2);
    }

    [Fact]
    public async Task A_second_qr_is_refused_while_the_first_is_still_live_and_when_the_order_is_paid()
    {
        var (order, path, first) = await StartAsync("takeaway-recreate-live-key");
        Orders.Set(order, B1, 90000);
        await Cashier1.Post(path, new { branchId = B1, amount = 90000 }).ShouldBe(409, "payment.online_pending");   // the live QR is for another amount
        PaymentRequestCalls.Should().Be(1);
        Orders.Set(order, B1, 100000);
        await Cashier1.PostOk(path + $"/{first}/cancel?branchId={B1}", new { });
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(201);
        (await Cashier1.Post(path, new { branchId = B1, amount = 100000 })).IsSuccessStatusCode.Should().BeFalse();   // paid: no QR
        PaymentRequestCalls.Should().Be(1);
    }

    [Fact]
    public async Task Cancelling_twice_is_idempotent_and_calls_payos_once()
    {
        var (_, path, payment) = await StartAsync("takeaway-cancel-twice-key");
        await Cashier1.PostOk(path + $"/{payment}/cancel?branchId={B1}", new { });
        (await Cashier1.PostOk(path + $"/{payment}/cancel?branchId={B1}", new { })).GetProperty("state").GetString().Should().Be("Released");
        CancelCalls.Should().Be(1);
    }

    [Theory]
    [InlineData("PAID", 100000)]
    [InlineData("UNDERPAID", 40000)]
    [InlineData("PENDING", 40000)]
    public async Task Money_at_payos_blocks_the_cancel_and_cash_stays_blocked(string status, long paid)
    {
        var (order, path, payment) = await StartAsync("takeaway-cancel-paid-" + status);
        _status = status; _paid = paid;
        await Cashier1.Post(path + $"/{payment}/cancel?branchId={B1}", new { }).ShouldBe(409);
        CancelCalls.Should().Be(0);
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(409);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task An_unconfirmed_cancel_changes_nothing(bool accepted, bool takesEffect)
    {
        var (order, path, payment) = await StartAsync("takeaway-cancel-unclear-" + accepted);
        _cancelAccepted = accepted; _cancelTakesEffect = takesEffect;
        await Cashier1.Post(path + $"/{payment}/cancel?branchId={B1}", new { }).ShouldBe(409, "payment.payos_cancel_unconfirmed");
        (await Cashier1.GetFromJsonAsync<System.Text.Json.JsonElement>(path + $"?branchId={B1}")).GetProperty("state").GetString().Should().Be("Pending");
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(409, "payment.online_pending");
    }

    [Fact]
    public async Task Another_branch_cashier_cannot_cancel_and_payos_is_not_called()
    {
        var (_, path, payment) = await StartAsync("takeaway-cancel-scope-key");
        var calls = _api.Calls.Count;
        await Cashier2.Post(path + $"/{payment}/cancel?branchId={B1}", new { }).ShouldBe(403);
        _api.Calls.Count.Should().Be(calls);
    }
}

public sealed class PayOsBillCancelTests : IAsyncLifetime
{
    private readonly PayOsBillFixture _f = new();
    public Task InitializeAsync() => _f.InitializeAsync();
    public Task DisposeAsync() { _f.Dispose(); return Task.CompletedTask; }
    private int CancelCalls => _f.Api.Calls.Count(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/cancel"));
    private async Task<BillView> StartAsync()
    {
        _f.BankQr = (description, amount) => PayOsBillFixture.BuildQr(description, amount);
        var draft = await _f.H.BillAsync(); (await _f.CreateAsync(draft)).EnsureSuccessStatusCode(); return await _f.H.BillAsync();
    }
    private Task<HttpResponseMessage> CancelAsync(BillView bill, HttpClient? caller = null) =>
        (caller ?? _f.H.Cashier).PostAsJsonAsync($"/api/v1/payments/bills/{bill.Id}/payments/{bill.Payment!.Id}/cancel", new { });

    [Fact]
    public async Task Verified_unpaid_bill_qr_is_cancelled_and_cash_can_then_be_collected()
    {
        var bill = await StartAsync();
        var response = await CancelAsync(bill); response.EnsureSuccessStatusCode();
        var released = (await response.Content.ReadFromJsonAsync<BillView>())!;
        released.Payment!.Released.Should().BeTrue(); released.Payment.Status.Should().Be("FAILED");
        released.Payment.CheckoutUrl.Should().BeNull(); released.Payment.BankQrPayload.Should().BeNull();
        CancelCalls.Should().Be(1);
        using (var open = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/cashier-shifts") { Content = JsonContent.Create(new { branchId = _f.H.Branch, openingCash = 100000, note = "Test drawer" }) })
        {
            open.Headers.Add("Idempotency-Key", "open-cashier-cancel-01"); (await _f.H.Cashier.SendAsync(open)).EnsureSuccessStatusCode();
        }
        var paid = await _f.H.CashAsync(await _f.H.BillAsync());
        paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
    }

    [Fact]
    public async Task Cancelling_twice_calls_payos_once()
    {
        var bill = await StartAsync();
        (await CancelAsync(bill)).EnsureSuccessStatusCode(); (await CancelAsync(bill)).EnsureSuccessStatusCode();
        CancelCalls.Should().Be(1);
    }

    [Fact]
    public async Task Money_at_payos_blocks_the_cancel_and_is_recorded()
    {
        var bill = await StartAsync();
        _f.QueryState = "PAID";
        await CancelAsync(bill).ShouldBe(409, "payment.payos_paid");
        CancelCalls.Should().Be(0);
        (await _f.H.BillAsync()).Status.Should().Be("PAID");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task An_unconfirmed_cancel_changes_nothing(bool accepted, bool takesEffect)
    {
        var bill = await StartAsync(); _f.CancelAccepted = accepted; _f.CancelTakesEffect = takesEffect;
        await CancelAsync(bill).ShouldBe(409, "payment.payos_cancel_unconfirmed");
        var current = await _f.H.BillAsync(); current.Payment!.Status.Should().Be("PENDING"); current.Payment.Released.Should().BeFalse();
        await _f.H.CollectAsync(current, "cash").ShouldBe(409, "payment.payos_cancel_unconfirmed");
        (await _f.H.BillAsync()).Payment!.Status.Should().Be("PENDING");
    }

    [Fact]
    public async Task Collecting_cash_cancels_the_waiting_payos_qr_first()
    {
        await StartAsync();
        using (var open = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/cashier-shifts") { Content = JsonContent.Create(new { branchId = _f.H.Branch, openingCash = 100000, note = "Test drawer" }) })
        {
            open.Headers.Add("Idempotency-Key", "open-cashier-switch-01"); (await _f.H.Cashier.SendAsync(open)).EnsureSuccessStatusCode();
        }
        var paid = await _f.H.CashAsync(await _f.H.BillAsync());
        paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
        CancelCalls.Should().Be(1);
    }

    [Fact]
    public async Task Collecting_cash_is_refused_when_payos_already_has_the_money()
    {
        var bill = await StartAsync(); _f.QueryState = "PAID";
        await _f.H.CollectAsync(bill, "cash").ShouldBe(409, "payment.payos_paid");
        CancelCalls.Should().Be(0);
        (await _f.H.BillAsync()).Status.Should().Be("PAID");
    }

    [Theory]
    [InlineData("CANCELLED")]
    [InlineData("EXPIRED")]
    [InlineData("FAILED")]
    public async Task A_payos_qr_that_payos_reports_failed_is_released_and_cash_can_be_collected(string payosState)
    {
        // The QR had a link, nobody paid it, and payOS itself now says it is cancelled, expired or failed: the table must not stay stuck.
        var bill = await StartAsync(); _f.QueryState = payosState;
        (await _f.QueryAsync(bill)).EnsureSuccessStatusCode();
        var failed = await _f.H.BillAsync(); failed.Payment!.Status.Should().Be("FAILED"); failed.Payment.Released.Should().BeTrue();
        failed.Payment.CheckoutUrl.Should().BeNull(); failed.Payment.BankQrPayload.Should().BeNull();
        using (var open = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/cashier-shifts") { Content = JsonContent.Create(new { branchId = _f.H.Branch, openingCash = 100000, note = "Test drawer" }) })
        {
            open.Headers.Add("Idempotency-Key", "open-cashier-released-" + payosState); (await _f.H.Cashier.SendAsync(open)).EnsureSuccessStatusCode();
        }
        var paid = await _f.H.CashAsync(await _f.H.BillAsync());
        paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
    }

    [Fact]
    public async Task A_payos_qr_that_is_still_pending_at_payos_is_not_released_by_a_query()
    {
        var bill = await StartAsync(); _f.QueryState = "PENDING";
        (await _f.QueryAsync(bill)).EnsureSuccessStatusCode();
        var current = await _f.H.BillAsync(); current.Payment!.Status.Should().Be("PENDING"); current.Payment.Released.Should().BeFalse();
    }

    [Fact]
    public async Task Querying_a_failed_qr_twice_releases_it_once()
    {
        var bill = await StartAsync(); _f.QueryState = "CANCELLED";
        (await _f.QueryAsync(bill)).EnsureSuccessStatusCode(); (await _f.QueryAsync(bill)).EnsureSuccessStatusCode();
        using var scope = _f.H.Payments.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        (await db.BillJournal.CountAsync(x => x.Kind == "QR_RELEASED")).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_payos_attempt_that_never_got_a_link_does_not_block_cash()
    {
        // payOS could not be reached when the QR was created: the attempt has no checkout URL and no bank QR, so nobody can have paid it.
        _f.LoseCreateAck = true; var draft = await _f.H.BillAsync(); await _f.CreateAsync(draft).ShouldBe(503);
        var pending = await _f.H.BillAsync(); pending.Payment!.CheckoutUrl.Should().BeNull(); pending.Payment.BankQrPayload.Should().BeNull();
        _f.QueryState = "CANCELLED"; (await _f.QueryAsync(pending)).EnsureSuccessStatusCode();
        var failed = await _f.H.BillAsync(); failed.Payment!.Status.Should().Be("FAILED"); failed.Payment.Released.Should().BeFalse();
        using (var open = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/cashier-shifts") { Content = JsonContent.Create(new { branchId = _f.H.Branch, openingCash = 100000, note = "Test drawer" }) })
        {
            open.Headers.Add("Idempotency-Key", "open-cashier-no-link-01"); (await _f.H.Cashier.SendAsync(open)).EnsureSuccessStatusCode();
        }
        var paid = await _f.H.CashAsync(await _f.H.BillAsync());
        paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
    }

    [Fact]
    public async Task Barista_and_other_branch_cannot_cancel_and_payos_is_not_called()
    {
        var bill = await StartAsync(); var calls = _f.Api.Calls.Count;
        using var barista = _f.H.Payments.As(AicosRoles.Barista, _f.H.Branch);
        await CancelAsync(bill, barista).ShouldBe(403);
        var foreign = _f.H.Payments.Branches.Add(_f.H.Tenant); using var cashier = _f.H.Payments.As(AicosRoles.Cashier, foreign);
        await CancelAsync(bill, cashier).ShouldBe(403);
        _f.Api.Calls.Count.Should().Be(calls);
    }
}
/// <summary>The fixed (no-amount) transfer QR printed on a bill, and the cashier's confirmation of a bank transfer on the Bill.</summary>
public sealed class PayOsTransferTests : IAsyncLifetime
{
    private readonly PayOsBillFixture _f = new();
    public Task InitializeAsync() => _f.InitializeAsync();
    public Task DisposeAsync() { _f.Dispose(); return Task.CompletedTask; }

    private static Dictionary<string, string> Tlv(string text)
    {
        var fields = new Dictionary<string, string>(); var i = 0;
        while (i < text.Length) { var length = int.Parse(text.Substring(i + 2, 2)); fields[text.Substring(i, 2)] = text.Substring(i + 4, length); i += 4 + length; }
        return fields;
    }
    private async Task<HttpResponseMessage> TransferAsync(BillView bill, decimal? received = null, bool confirm = true, string key = "transfer-stable-key", HttpClient? caller = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/payments/bills/{bill.Id}/payments/transfer")
        { Content = JsonContent.Create(new CollectBillRequest(_f.H.Session, bill.Fingerprint, received ?? bill.Quote.Total, confirm)) };
        request.Headers.Add("Idempotency-Key", key);
        return await (caller ?? _f.H.Cashier).SendAsync(request);
    }

    [Fact]
    public void Static_qr_has_no_amount_and_carries_account_bank_and_content()
    {
        var qr = PayOsBankQr.BuildStatic(PayOsBillFixture.Bin, PayOsBillFixture.Account, "AICOS S05 4AA6882F")!;
        qr.Should().NotBeNull();
        var top = Tlv(qr);
        top["00"].Should().Be("01"); top["01"].Should().Be("11"); top["53"].Should().Be("704"); top["58"].Should().Be("VN");
        top.Should().NotContainKey("54");
        PayOsBankQr.Crc(qr[..^4]).Should().Be(top["63"]);
        var bank = Tlv(Tlv(top["38"])["01"]); bank["00"].Should().Be(PayOsBillFixture.Bin); bank["01"].Should().Be(PayOsBillFixture.Account);
        Tlv(top["62"])["08"].Should().Be("AICOS S05 4AA6882F");
        PayOsBankQr.TryValidate(qr, 1000, PayOsBillFixture.Account, PayOsBillFixture.Bin, "AICOS S05 4AA6882F", out _).Should().BeFalse("it is not a dynamic QR");
    }

    [Theory]
    [InlineData(null, "0123456789", "X")]
    [InlineData("97042", "0123456789", "X")]
    [InlineData("970422", "01234x6789", "X")]
    [InlineData("970422", "0123456789", "")]
    [InlineData("970422", "0123456789", "WAY TOO LONG CONTENT FOR A BANK APP")]
    [InlineData("970422", "0123456789", "bad$char")]
    public void Static_qr_is_not_built_from_bad_input(string? bin, string account, string content) =>
        PayOsBankQr.BuildStatic(bin, account, content).Should().BeNull();

    [Fact]
    public async Task Transfer_qr_endpoint_serves_the_fixed_qr_only_to_staff_of_an_enabled_branch()
    {
        var ok = await _f.H.Cashier.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/payments/staff/transfer-qr?branchId={_f.H.Branch}&content=aicos s05 4aa6");
        ok.GetProperty("available").GetBoolean().Should().BeTrue();
        ok.GetProperty("content").GetString().Should().Be("AICOS S05 4AA6");
        ok.GetProperty("accountTail").GetString().Should().Be("6789");
        Tlv(ok.GetProperty("payload").GetString()!)["01"].Should().Be("11");
        await _f.H.Cashier.GetAsync($"/api/v1/payments/staff/transfer-qr?branchId={_f.H.Branch}&content=bad$char").ShouldBe(400);
        using var barista = _f.H.Payments.As(AicosRoles.Barista, _f.H.Branch);
        await barista.GetAsync($"/api/v1/payments/staff/transfer-qr?branchId={_f.H.Branch}").ShouldBe(403);
        _f.Options.ReceivingBankBin = null;
        (await _f.H.Cashier.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/payments/staff/transfer-qr?branchId={_f.H.Branch}")).GetProperty("available").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Cashier_confirmed_transfer_pays_the_bill_once_without_a_drawer_and_without_change()
    {
        var draft = await _f.H.BillAsync();
        var response = await TransferAsync(draft); response.EnsureSuccessStatusCode();
        var paid = (await response.Content.ReadFromJsonAsync<BillView>())!;
        paid.Status.Should().Be("PAID"); paid.NeedsReconciliation.Should().BeFalse();
        paid.Payment!.Method.Should().Be("Transfer"); paid.Payment.Status.Should().Be("SUCCEEDED");
        paid.Payment.AmountTendered.Should().Be(draft.Quote.Total); paid.Payment.Change.Should().BeNull();
        (await TransferAsync(draft)).EnsureSuccessStatusCode();                                       // same key: a replay, not a second payment
        using var scope = _f.H.Payments.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        (await db.BillAttempts.CountAsync()).Should().Be(1); (await db.BillJournal.CountAsync(x => x.Kind == "PAID")).Should().Be(1);
        (await db.Collections.SingleAsync()).Method.Should().Be("Transfer");
    }

    [Fact]
    public async Task Transfer_needs_enough_money_an_explicit_confirmation_and_no_pending_qr()
    {
        var draft = await _f.H.BillAsync();
        await TransferAsync(draft, received: draft.Quote.Total - 1, key: "transfer-short-key").ShouldBe(400);
        await TransferAsync(draft, confirm: false, key: "transfer-unconfirmed-key").ShouldBe(400);
        (await _f.CreateAsync(draft)).EnsureSuccessStatusCode();
        _f.CancelAccepted = false; _f.CancelTakesEffect = false;
        await TransferAsync(await _f.H.BillAsync(), key: "transfer-blocked-key").ShouldBe(409, "payment.payos_cancel_unconfirmed");
        (await _f.H.BillAsync()).Status.Should().Be("UNPAID");
    }

    [Fact]
    public async Task Transfer_is_refused_for_the_wrong_role_branch_or_a_disabled_channel()
    {
        var draft = await _f.H.BillAsync();
        using var barista = _f.H.Payments.As(AicosRoles.Barista, _f.H.Branch);
        await TransferAsync(draft, key: "transfer-barista-key", caller: barista).ShouldBe(403);
        var foreign = _f.H.Payments.Branches.Add(_f.H.Tenant); using var cashier = _f.H.Payments.As(AicosRoles.Cashier, foreign);
        await TransferAsync(draft, key: "transfer-foreign-key", caller: cashier).ShouldBe(403);
        _f.Options.StaffPaymentsEnabled = false;
        await TransferAsync(draft, key: "transfer-off-key").ShouldBe(503);
        (await _f.H.BillAsync()).Status.Should().Be("DRAFT");
    }
}
/// <summary>A takeaway order paid by a bank transfer the cashier confirmed (fixed transfer QR, no drawer).</summary>
public sealed class TakeawayTransferTests : PaymentTestBase
{
    private readonly FakePayOsApi _api;
    public TakeawayTransferTests() : this(new FakePayOsApi()) { }
    private TakeawayTransferTests(FakePayOsApi api) : base(s =>
    {
        s.Configure<PayOsOptions>(o => { o.StaffPaymentsEnabled = true; o.ReceivingAccountNumber = PayOsBillFixture.Account; o.ReceivingBankBin = PayOsBillFixture.Bin;
            o.MerchantTenantId = ServiceFactory<PaymentsService, PaymentsDbContext>.DefaultTenantId;
            o.ReturnUrl = "https://aicos.example.test/api/v1/payments/payos/return"; o.ResultPageUrl = "https://aicos.example.test/result"; });
        s.AddHttpClient(PayOsGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => api);
    })
    {
        _api = api;
        api.Answer = call => call.Method == HttpMethod.Post
            ? PayOsBillFixture.Signed(new Dictionary<string, object> { ["orderCode"] = call.Body!.Value.GetProperty("orderCode").GetInt64(),
                ["amount"] = call.Body.Value.GetProperty("amount").GetInt64(), ["currency"] = "VND", ["accountNumber"] = PayOsBillFixture.Account,
                ["checkoutUrl"] = "https://pay.payos.vn/web/transfer-test", ["status"] = "PENDING" })
            : new { code = "00", data = new { orderCode = 1, amount = 100000, amountPaid = 0, status = "PENDING", id = "x" } };
        Super.PostOk(Providers, new { code = "PayOS", displayName = "Isolated payOS", mode = "Sandbox", merchantId = "isolated-client",
            apiKey = "isolated-api-key", secretKey = PayOsBillFixture.Key,
            callbackUrl = "https://aicos.example.test/api/v1/payments/payos/webhook" }).GetAwaiter().GetResult();
        SetProviderEnabledAsync("PayOS", true).GetAwaiter().GetResult();
        Admin.Put(Merchants, new { providerCode = "PayOS", isEnabled = true }).ShouldBe(201).GetAwaiter().GetResult();
    }

    private Guid NewOrder() { var order = Guid.NewGuid(); Orders.Set(order, B1, 100000); return order; }
    private Task<HttpResponseMessage> Transfer(Guid order, decimal? received = 100000, string key = "takeaway-transfer-key", HttpClient? caller = null)
    {
        var client = caller ?? Cashier1; client.DefaultRequestHeaders.Remove("Idempotency-Key"); client.DefaultRequestHeaders.Add("Idempotency-Key", key);
        return client.PostAsJsonAsync(Tx + "/transfer", new { branchId = B1, orderId = order, amount = 100000, amountTendered = received });
    }

    [Fact]
    public async Task Confirmed_transfer_pays_the_order_once_and_tells_ordering_it_was_a_bank_transfer()
    {
        var order = NewOrder();
        var response = await Transfer(order); response.StatusCode.Should().Be(System.Net.HttpStatusCode.Created);
        var payment = (await response.Body()).GetProperty("payment");
        (payment.GetProperty("method").GetString(), payment.GetProperty("status").GetString()).Should().Be(("Transfer", "Succeeded"));
        (await Transfer(order)).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);                       // same key: a replay
        var succeeded = F.Events.Published.OfType<PaymentSucceededEvent>().ToList();   // a replay may repeat the event; consumers are idempotent
        succeeded.Should().NotBeEmpty(); succeeded.Should().OnlyContain(e => e.Method == "VietQR" && e.OrderId == order);
        F.Events.Published.OfType<CashPaymentRecordedEvent>().Should().BeEmpty();
        await Cashier1.Post(Tx + "/cash", new { branchId = B1, orderId = order, amount = 100000 }).ShouldBe(409, "payment.already_paid");
    }

    [Fact]
    public async Task Transfer_needs_enough_money_and_no_pending_online_payment()
    {
        var order = NewOrder();
        await Transfer(order, received: 99999, key: "takeaway-transfer-short").ShouldBe(400);
        await Transfer(order, received: null, key: "takeaway-transfer-none").ShouldBe(400);
        Cashier1.DefaultRequestHeaders.Remove("Idempotency-Key"); Cashier1.DefaultRequestHeaders.Add("Idempotency-Key", "takeaway-transfer-qr-key");
        await Cashier1.PostOk($"/api/v1/payments/staff/takeaway/{order}/payos", new { branchId = B1, amount = 100000 });
        await Transfer(order, key: "takeaway-transfer-blocked").ShouldBe(409, "payment.online_pending");
    }

    [Fact]
    public async Task Transfer_is_refused_for_another_branch_or_when_the_channel_is_off()
    {
        var order = NewOrder();
        await Transfer(order, key: "takeaway-transfer-foreign", caller: Cashier2).ShouldBe(403);
        F.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<PayOsOptions>>().Value.StaffPaymentsEnabled = false;
        await Transfer(order, key: "takeaway-transfer-off").ShouldBe(503);
    }
}