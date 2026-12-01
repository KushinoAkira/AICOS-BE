using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Features.Payments;

namespace AICOS.Services.IntegrationTests;

/// <summary>
/// What a customer's banking app can scan. <c>CheckoutUrl</c> is a web page: drawn as a QR it is rejected by every bank ("invalid QR"),
/// so the response must also carry the verified VietQR payload, and only while the payOS attempt is pending and not expired.
/// </summary>
public sealed class PaymentResponseBankQrTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private const string Qr = "00020101021238570010A000000727012700069704220113VQRQAOAZY47780208QRIBFTTA53037045405120005802VN62120808AICOS64626304AE50";
    private const string Url = "https://pay.payos.vn/web/437f5f05f8294ffcaebc8e6c2ed2c419";

    private static Payment Pending(string method = PaymentProvider.PayOsCode, string? qr = Qr, DateTime? expires = null)
    {
        var p = new Payment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 12000m, method, "AICOS ORD-1");
        p.SetCheckout(Url, expires ?? Now.AddMinutes(10), qr);
        return p;
    }

    [Fact]
    public void A_pending_payos_attempt_carries_the_bank_qr_next_to_the_checkout_link()
    {
        var r = PaymentResponse.From(Pending(), utcNow: Now);
        r.BankQrPayload.Should().Be(Qr);
        r.BankQrFormat.Should().Be("VietQR-EMV");
        r.CheckoutUrl.Should().Be(Url, "the legacy field keeps its meaning");
    }

    [Fact]
    public void An_expired_attempt_carries_no_bank_qr()
    {
        var r = PaymentResponse.From(Pending(expires: Now.AddSeconds(-1)), utcNow: Now);
        r.BankQrPayload.Should().BeNull();
        r.BankQrFormat.Should().BeNull();
    }

    [Fact]
    public void An_attempt_exactly_at_its_expiry_carries_no_bank_qr() =>
        PaymentResponse.From(Pending(expires: Now), utcNow: Now).BankQrPayload.Should().BeNull();

    [Fact]
    public void A_final_attempt_carries_no_bank_qr()
    {
        var paid = Pending(); paid.MarkSucceeded("ref", Now);
        PaymentResponse.From(paid, utcNow: Now).BankQrPayload.Should().BeNull();
        var expired = Pending(); expired.MarkExpired();
        PaymentResponse.From(expired, utcNow: Now).BankQrPayload.Should().BeNull();
        var cancelled = Pending(); cancelled.Cancel("customer");
        PaymentResponse.From(cancelled, utcNow: Now).BankQrPayload.Should().BeNull();
    }

    [Fact]
    public void Another_provider_or_a_missing_payload_never_produces_one()
    {
        PaymentResponse.From(Pending(method: "Momo"), utcNow: Now).BankQrPayload.Should().BeNull();
        PaymentResponse.From(Pending(method: Payment.CashMethod), utcNow: Now).BankQrPayload.Should().BeNull();
        PaymentResponse.From(Pending(qr: null), utcNow: Now).BankQrPayload.Should().BeNull();
        PaymentResponse.From(Pending(qr: ""), utcNow: Now).BankQrFormat.Should().BeNull();
    }
}
