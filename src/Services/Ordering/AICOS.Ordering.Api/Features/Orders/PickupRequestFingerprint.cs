using System.Security.Cryptography;
using System.Text;

namespace AICOS.Ordering.Api.Features.Orders;

/// <summary>
/// A fingerprint of what a customer asked for when placing a pickup order: branch, slot, note, voucher and the lines (product, quantity, options, note).
/// The same Idempotency-Key must always carry the same fingerprint; a key reused for another request is refused instead of answered with the old order.
/// Order of the lines and of the options does not matter, so a retry that lists them differently is still the same request.
/// </summary>
public static class PickupRequestFingerprint
{
    public static string Compute(CreatePickupOrderRequest request)
    {
        var lines = (request.Items ?? [])
            .Select(i => string.Join(
                '|',
                i.ProductId?.ToString("N") ?? string.Empty,
                i.Quantity?.ToString() ?? string.Empty,
                string.Join(',', (i.OptionIds ?? []).Select(o => o.ToString("N")).Order(StringComparer.Ordinal)),
                (i.Note ?? string.Empty).Trim()))
            .Order(StringComparer.Ordinal);
        var slot = request.SlotStartUtc is { } s ? DateTime.SpecifyKind(s, DateTimeKind.Utc).ToString("yyyyMMddTHHmmssZ") : string.Empty;
        var canonical = string.Join(
            '\n',
            request.BranchId?.ToString("N") ?? string.Empty,
            slot,
            (request.Note ?? string.Empty).Trim(),
            (request.PromotionCode ?? string.Empty).Trim().ToUpperInvariant(),
            string.Join(';', lines));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
