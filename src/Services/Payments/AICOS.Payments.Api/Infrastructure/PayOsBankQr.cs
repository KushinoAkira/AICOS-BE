using System.Globalization;
using System.Text;

namespace AICOS.Payments.Api.Infrastructure;

/// <summary>
/// The VietQR (EMVCo / NAPAS) payload payOS returns as <c>data.qrCode</c>, which a customer's banking app scans to fill in the
/// receiving account, the amount and the transfer content. It is accepted only when its structure, CRC and every field that
/// matters agree with the request and the receiving account: it is never rebuilt from the checkout link, and the CRC proves
/// the format only (the HMAC over the whole create response, checked by the gateway, is what proves it came from payOS).
/// </summary>
public static class PayOsBankQr
{
    public const int MaxLength = 512;
    private const string NapasGuid = "A000000727";
    private const string TransferService = "QRIBFTTA";

    /// <summary>
    /// A fixed VietQR (EMVCo static initiation, no amount) for the receiving account, with an optional transfer content. The customer types the
    /// amount in their banking app. Returns null when the account, bank BIN or content cannot form a valid payload.
    /// </summary>
    public static string? BuildStatic(string? bin, string? account, string? content)
    {
        if (string.IsNullOrEmpty(bin) || bin.Length != 6 || !bin.All(char.IsAsciiDigit)
            || string.IsNullOrEmpty(account) || account.Length > 19 || !account.All(char.IsAsciiDigit)) return null;
        if (content is not null && (content.Length is 0 or > 25 || content.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == ' '))))
            return null;
        static string F(string tag, string value) => tag + value.Length.ToString("00", CultureInfo.InvariantCulture) + value;
        var bank = F("00", bin) + F("01", account);
        var body = F("00", "01") + F("01", "11") + F("38", F("00", NapasGuid) + F("01", bank) + F("02", TransferService)) + F("53", "704") + F("58", "VN")
            + (content is null ? "" : F("62", F("08", content))) + "6304";
        return body + Crc(body);
    }

    /// <summary>CRC-16/CCITT-FALSE as EMVCo defines it: polynomial 0x1021, initial value 0xFFFF, no reflection.</summary>
    public static string Crc(string dataIncludingCrcTagAndLength)
    {
        var crc = 0xFFFF;
        foreach (var b in Encoding.ASCII.GetBytes(dataIncludingCrcTagAndLength))
        {
            crc ^= b << 8;
            for (var i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF;
        }

        return crc.ToString("X4", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// True when <paramref name="payload"/> is a well-formed dynamic VietQR for exactly this amount, receiving account and transfer
    /// content (and bank BIN when payOS named one). <paramref name="reason"/> is a stable code, never the payload itself.
    /// </summary>
    public static bool TryValidate(string? payload, long amount, string? account, string? bin, string description, out string reason)
    {
        reason = "missing";
        if (string.IsNullOrWhiteSpace(payload)) return false;
        reason = "format";
        if (payload.Length is < 40 or > MaxLength || payload.Any(c => c is < ' ' or > '~')) return false;
        if (!TryParse(payload, out var top) || !top.TryGetValue("63", out var crc) || crc.Length != 4) return false;
        // The CRC covers everything up to and including the "6304" that introduces it, so it must be the last field.
        if (!payload.EndsWith("6304" + crc, StringComparison.Ordinal)) return false;
        reason = "crc";
        if (!string.Equals(Crc(payload[..^4]), crc, StringComparison.Ordinal)) return false;

        reason = "format";
        if (Get(top, "00") != "01" || Get(top, "01") != "12" || Get(top, "53") != "704" || Get(top, "58") != "VN") return false;
        reason = "amount";
        if (Get(top, "54") != amount.ToString(CultureInfo.InvariantCulture)) return false;

        reason = "account";
        if (string.IsNullOrWhiteSpace(account) || !top.TryGetValue("38", out var template) || !TryParse(template, out var napas)) return false;
        if (Get(napas, "00") != NapasGuid || Get(napas, "02") != TransferService) return false;
        if (!napas.TryGetValue("01", out var beneficiary) || !TryParse(beneficiary, out var bank)) return false;
        if (Get(bank, "01") != account) return false;
        if (!string.IsNullOrWhiteSpace(bin) && Get(bank, "00") != bin) { reason = "bin"; return false; }

        reason = "content";
        if (!top.TryGetValue("62", out var additional) || !TryParse(additional, out var extra) || Get(extra, "08") != description) return false;
        reason = "";
        return true;
    }

    private static string? Get(Dictionary<string, string> fields, string tag) => fields.TryGetValue(tag, out var value) ? value : null;

    /// <summary>Parses tag(2) + length(2) + value; a tag that appears twice, a short value or trailing bytes make it invalid.</summary>
    private static bool TryParse(string text, out Dictionary<string, string> fields)
    {
        fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        while (i < text.Length)
        {
            if (i + 4 > text.Length) return false;
            var tag = text.Substring(i, 2);
            if (!int.TryParse(text.AsSpan(i + 2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var length) || i + 4 + length > text.Length) return false;
            if (!fields.TryAdd(tag, text.Substring(i + 4, length))) return false;
            i += 4 + length;
        }

        return fields.Count > 0;
    }
}
