using System.Text.Json;
using AICOS.Contracts.Billing;
namespace AICOS.Payments.Api.Features.SessionBilling;

public sealed record CollectBillRequest(Guid SessionId, string Fingerprint, decimal? AmountTendered = null, bool ConfirmReceived = false, string? ProviderCode = null);
/// <summary>
/// <c>BankQrPayload</c> is additive: the provider's verified bank (VietQR) payload of a PENDING payOS attempt, with
/// <c>BankQrFormat</c> "VietQR-EMV". It is null once the attempt is final, and <c>CheckoutUrl</c> keeps its old meaning.
/// </summary>
public sealed record BillAttemptView(Guid Id, string Method, string Status, string TransactionRef, string? CheckoutUrl,
    decimal Amount, decimal? AmountTendered, decimal? Change, DateTime? PaidAtUtc, Guid? CashierUserId = null, string? ProviderCode = null,
    string? BankQrPayload = null, string? BankQrFormat = null, bool Released = false, DateTime? ExpiresAtUtc = null);
public sealed record BillView(Guid Id, Guid SessionId, Guid BranchId, string Status, long Version, string Fingerprint,
    SessionBillQuote Quote, bool NeedsReconciliation, bool OrderingAcknowledged, BillAttemptView? Payment, bool ProviderIsTest = false, bool QrAvailable = false, string? QrProviderCode = null)
{
    public static BillAttemptView View(BillAttempt p)
    {
        // A final attempt is never advertised as something to scan.
        var bankQr = p.Status == "PENDING" && p.Provider == "PayOS" && !string.IsNullOrEmpty(p.BankQrPayload) ? p.BankQrPayload : null;
        return new(p.Id, p.Method, p.Status, p.TransactionRef, p.CheckoutUrl,
            p.Amount, p.Tendered, p.Method == "Cash" && p.Tendered is { } t ? t - p.Amount : null, p.PaidAtUtc, p.CreatedByUserId, p.Provider,
            bankQr, bankQr is null ? null : "VietQR-EMV", p.IsReleased,
            bankQr is null ? null : p.CreatedAtUtc.AddMinutes(Infrastructure.PayOs.DefaultLinkMinutes));
    }
    public static BillView From(SessionBill b, BillAttempt? p, bool testProvider = false) => new(b.Id, b.SessionId, b.BranchId,
        b.Status, b.Version, b.Fingerprint, JsonSerializer.Deserialize<SessionBillQuote>(b.QuoteJson)!, b.NeedsReconciliation,
        b.OrderingAcknowledged, p is null ? null : View(p), testProvider);
}
