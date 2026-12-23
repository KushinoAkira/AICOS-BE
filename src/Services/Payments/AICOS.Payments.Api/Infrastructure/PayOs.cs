using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.Payments.Api.Infrastructure;

/// <summary>
/// Where payOS lives and where it sends the customer back (section <c>Payments:PayOs</c>). The client id, API key and checksum key are the
/// credentials of the PayOS provider row (merchant id, API key, secret key; set by the platform admin, stored encrypted);
/// <see cref="ClientId"/>, <see cref="ApiKey"/> and <see cref="ChecksumKey"/> here only seed that row on a fresh database.
/// </summary>
public sealed class PayOsOptions
{
    public const string SectionName = "Payments:PayOs";

    public string ApiUrl { get; set; } = "https://api-merchant.payos.vn";

    /// <summary>Where payOS sends the browser after paying or cancelling: the return endpoint of this service, reached through the gateway.</summary>
    public string ReturnUrl { get; set; } = "http://localhost:8080/api/v1/payments/payos/return";

    /// <summary>The web page that shows the result; the return endpoint redirects there with paymentId, orderId and status.</summary>
    public string ResultPageUrl { get; set; } = "http://localhost:8443/thanh-toan/ket-qua";

    /// <summary>The page a brand owner returns to after paying a plan fee at the payOS checkout page (the registration page).</summary>
    public string? PlanResultPageUrl { get; set; }

    /// <summary>The registration page: the configured address, otherwise the website that already shows the payment result, so a deployment never sends the owner to localhost.</summary>
    public string PlanPageUrl => !string.IsNullOrWhiteSpace(PlanResultPageUrl)
        ? PlanResultPageUrl
        : new Uri(new Uri(ResultPageUrl), "/register-brand").ToString();

    public string? ClientId { get; set; }

    public string? ApiKey { get; set; }

    public string? ChecksumKey { get; set; }
    public bool StaffPaymentsEnabled { get; set; }
    public Guid? MerchantTenantId { get; set; }
    public string? ReceivingAccountNumber { get; set; }

    /// <summary>The 6-digit BIN of the bank holding <see cref="ReceivingAccountNumber"/>; only needed for the fixed (no-amount) transfer QR.</summary>
    public string? ReceivingBankBin { get; set; }
}

/// <summary>The keys of the platform's payOS payment channel.</summary>
public sealed record PayOsCredentials(string ClientId, string ApiKey, string ChecksumKey)
{
    /// <summary>Null when the PayOS provider was never set up or misses one of its keys.</summary>
    public static async Task<PayOsCredentials?> LoadAsync(PaymentsDbContext db, SecretProtector protector, CancellationToken ct)
    {
        var provider = await db.PaymentProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Code == PaymentProvider.PayOsCode, ct);
        if (string.IsNullOrWhiteSpace(provider?.MerchantId) || provider.ApiKeyEncrypted is null || provider.SecretKeyEncrypted is null)
        {
            return null;
        }

        return new PayOsCredentials(provider.MerchantId, protector.Unprotect(provider.ApiKeyEncrypted), protector.Unprotect(provider.SecretKeyEncrypted));
    }
}

/// <summary>
/// payOS names a payment by a whole number (orderCode, at most 2^53 - 1). Ours is the first 13 hex digits of the transaction reference
/// ("AICOS" + hex), which fit in 52 bits, so the payment is found again from the orderCode without storing anything new.
/// </summary>
public static class PayOs
{
    private const string Prefix = "AICOS";
    private const int Digits = 13;

    /// <summary>Marks (in Exception.Data) a refusal where payOS answered and made no link, so the attempt holds no money and is closed as failed.</summary>
    public const string RefusedMarker = "payos.refused";
    private const long MaxOrderCode = (1L << (Digits * 4)) - 1;

    public static long OrderCodeOf(string transactionRef) =>
        transactionRef.StartsWith("BILL", StringComparison.Ordinal)
            ? BillCodeBase + long.Parse(transactionRef.AsSpan(4, Digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            : long.Parse(transactionRef.AsSpan(Prefix.Length, Digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    // The upper half of payOS's safe integer range belongs only to aggregate Bills.
    public const long BillCodeBase = 1L << 52;
    public static string? BillReferencePrefixOf(long code) => code >= BillCodeBase && code < (1L << 53)
        ? "BILL" + (code - BillCodeBase).ToString("x13", CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// A plan fee paid at registration has no order and no stored row: payOS itself is the record. Its orderCode sits in the last
    /// 2^30 numbers of the safe range (the top of the bill range), the transfer content starts with <see cref="PlanDescriptionPrefix"/>,
    /// and anything that needs to know whether it was paid asks payOS for that orderCode.
    /// </summary>
    public const long PlanCodeBase = (1L << 53) - (1L << 30);
    public const string PlanDescriptionPrefix = "AICOSPLAN";
    public static bool IsPlanCode(long code) => code >= PlanCodeBase && code < (1L << 53);
    public static long NewPlanCode() => PlanCodeBase + RandomNumberGenerator.GetInt32(0, 1 << 30);
    public static string PlanDescription(long code) => PlanDescriptionPrefix + (code % 10000).ToString("D4", CultureInfo.InvariantCulture);

    /// <summary>
    /// payOS may hand each payment link its own virtual account ("VQ" + letters/digits, observed with an MB Bank channel) instead of the
    /// channel's bank account; transfers to it settle into the channel account. Only trusted inside an HMAC-verified payOS message.
    /// </summary>
    public static bool IsVirtualAccount(string? value) => value is { Length: >= 8 and <= 30 } && value.StartsWith("VQ", StringComparison.Ordinal)
        && value.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'));

    /// <summary>The receiving account of a signed payOS message: the pinned channel account, or a payOS virtual account of that channel.</summary>
    public static bool IsChannelAccount(string? value, string? pinned) => !string.IsNullOrEmpty(value)
        && (string.Equals(value, pinned, StringComparison.Ordinal) || IsVirtualAccount(value));

    /// <summary>How long a payOS link created without an explicit expiry stays payable.</summary>
    public const int DefaultLinkMinutes = 15;

    public static bool IsCheckoutUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.Host == "pay.payos.vn" && uri.Port == 443 && uri.UserInfo == ""
        && uri.AbsolutePath.StartsWith("/web/", StringComparison.Ordinal) && uri.AbsolutePath.Length > 5 && uri.Fragment == "";

    /// <summary>The start of the transaction reference an orderCode came from; null for a number we never handed out.</summary>
    public static string? TransactionRefPrefixOf(long orderCode) =>
        orderCode is > 0 and <= MaxOrderCode ? Prefix + orderCode.ToString("X" + Digits, CultureInfo.InvariantCulture) : null;

    /// <summary>The transfer content the customer sees: short, because some banks keep only 9 characters.</summary>
    public static string Description(string transactionRef) => "AICOS" + transactionRef[^4..];

    public static long UnixSeconds(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
}

/// <summary>
/// payOS signatures: HMAC-SHA256 (hex) with the checksum key. A payment request is signed over amount, cancelUrl, description, orderCode
/// and returnUrl; a webhook over every field of its data, sorted by name, joined as key=value with &amp;. Values are not encoded, so
/// (like payOS's own libraries) data that could shift the delimiters is refused before the signature is checked.
/// </summary>
public static class PayOsSignature
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private static readonly string[] CoreIntegers = ["orderCode", "amount"];
    private static readonly string[] CoreStrings = ["description", "accountNumber", "reference", "transactionDateTime", "currency", "paymentLinkId", "code", "desc"];
    private static readonly string[] OptionalStrings = ["counterAccountBankId", "counterAccountBankName", "counterAccountName", "counterAccountNumber", "virtualAccountName", "virtualAccountNumber"];

    public static string Hmac(string key, string data) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    public static string OfPaymentRequest(string checksumKey, long amount, string cancelUrl, string description, long orderCode, string returnUrl) =>
        Hmac(checksumKey, string.Create(CultureInfo.InvariantCulture, $"amount={amount}&cancelUrl={cancelUrl}&description={description}&orderCode={orderCode}&returnUrl={returnUrl}"));

    /// <summary>The string a webhook's data is signed over, or null when the data has a shape payOS never sends.</summary>
    public static string? CanonicalWebhookData(JsonElement data) => CanonicalData(data, true);
    private static string? CanonicalData(JsonElement data, bool webhook)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in data.EnumerateObject())
        {
            if (!IsValidKey(field.Name) || fields.ContainsKey(field.Name))
            {
                return null;
            }

            string text;
            switch (field.Value.ValueKind)
            {
                case JsonValueKind.Null:
                    text = string.Empty;
                    break;
                case JsonValueKind.String:
                    text = field.Value.GetString()!;
                    if (text.Contains('=', StringComparison.Ordinal))
                    {
                        return null;
                    }

                    break;
                case JsonValueKind.Number when IsSafeInteger(field.Value, out var number):
                    text = number.ToString(CultureInfo.InvariantCulture);
                    break;
                default:
                    return null;
            }

            fields[field.Name] = text;
        }

        if (webhook && (CoreIntegers.Any(k => !data.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Number)
            || CoreStrings.Any(k => !data.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.String)
            || OptionalStrings.Any(k => data.TryGetProperty(k, out var v) && v.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))))
        {
            return null;
        }

        return string.Join("&", fields.Select(f => $"{f.Key}={f.Value}"));
    }

    /// <summary>Whether a webhook body (<c>{ code, desc, success, data, signature }</c>) was signed with this checksum key.</summary>
    public static bool VerifyWebhook(string checksumKey, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("data", out var data)
            || !body.TryGetProperty("signature", out var signature)
            || signature.ValueKind != JsonValueKind.String
            || CanonicalWebhookData(data) is not { } canonical)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Hmac(checksumKey, canonical)), Encoding.UTF8.GetBytes(signature.GetString() ?? string.Empty));
    }

    public static bool VerifyCreateResponse(string checksumKey, JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("data", out var data)
        && body.TryGetProperty("signature", out var signature) && signature.ValueKind == JsonValueKind.String
        && CanonicalData(data, false) is { } canonical
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Hmac(checksumKey, canonical)), Encoding.UTF8.GetBytes(signature.GetString() ?? ""));

    private static bool IsValidKey(string key) =>
        key.Length > 0 && key != "__proto__" && key.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_');

    private static bool IsSafeInteger(JsonElement value, out long number) =>
        value.TryGetInt64(out number) && number is >= -MaxSafeInteger and <= MaxSafeInteger;
}

/// <summary>
/// payOS: the customer pays by bank transfer (VietQR) on payOS's checkout page, into the bank account linked to the platform's payOS
/// channel. The result comes back through the webhook and the browser return (see <c>PayOsEndpoints</c>); the status query reads the
/// payment link from payOS. payOS has no refund API: a refund has to be transferred back by hand.
/// </summary>
/// <summary>What payOS confirmed when staff asked to cancel an unpaid payment link.</summary>
public enum PayOsCancelOutcome { Cancelled, Paid, Unconfirmed }

public sealed class PayOsGateway(
    IServiceScopeFactory scopes, SecretProtector protector, IHttpClientFactory http, IOptions<PayOsOptions> options, TimeProvider clock, ILogger<PayOsGateway> logger)
    : IPaymentGateway
{
    public const string HttpClientName = "payos";

    public string Code => PaymentProvider.PayOsCode;

    public async Task<GatewayCheckout> CreatePaymentAsync(GatewayPaymentRequest r, CancellationToken ct) =>
        await CreateLinkAsync(PayOs.OrderCodeOf(r.TransactionRef), decimal.ToInt64(r.Amount), PayOs.Description(r.TransactionRef), r.ExpiresAtUtc, ct);

    /// <summary>A payment link for a plan fee: the same signed request and checks as an order payment, with its own order code.</summary>
    public Task<GatewayCheckout> CreatePlanLinkAsync(long orderCode, decimal amount, DateTime expiresAtUtc, CancellationToken ct) =>
        CreateLinkAsync(orderCode, decimal.ToInt64(amount), PayOs.PlanDescription(orderCode), expiresAtUtc, ct);

    private async Task<GatewayCheckout> CreateLinkAsync(long orderCode, long amount, string description, DateTime? expiresAtUtc, CancellationToken ct)
    {
        var credentials = await CredentialsAsync(ct)
            ?? throw new BusinessRuleException("payment.payos_not_configured", "payOS has no client id, API key or checksum key yet.");
        var returnUrl = options.Value.ReturnUrl;
        var expiresAt = expiresAtUtc ?? clock.GetUtcNow().UtcDateTime.AddMinutes(PayOs.DefaultLinkMinutes);
        var body = new
        {
            orderCode,
            amount,
            description,
            cancelUrl = returnUrl,
            returnUrl,
            expiredAt = PayOs.UnixSeconds(expiresAt),
            signature = PayOsSignature.OfPaymentRequest(credentials.ChecksumKey, amount, returnUrl, description, orderCode, returnUrl),
        };

        var answer = await SendAsync(credentials, HttpMethod.Post, "/v2/payment-requests", body, ct);
        if (answer is null && options.Value.StaffPaymentsEnabled) throw new DependencyUnavailableException("payos-checkout");
        if (answer is not { } json || Text(json, "code") != "00" || !json.TryGetProperty("data", out var data) || Text(data, "checkoutUrl") is not { Length: > 0 } checkoutUrl)
        {
            var reason = answer is { } failed ? $"{Text(failed, "code")} {Text(failed, "desc")}".Trim() : "no answer";
            logger.LogWarning("payOS did not create the payment link: {Reason}.", reason);
            // payOS answered and refused (any code but 231 "this order code already exists"): no link exists, so no money can come in on it.
            if (answer is { } refused && Text(refused, "code") is { Length: > 0 } refusal && refusal != "00" && refusal != "231")
                throw new BusinessRuleException("payment.payos_failed", $"payOS did not create the payment link ({reason}).") { Data = { [PayOs.RefusedMarker] = true } };
            if (options.Value.StaffPaymentsEnabled) throw new DependencyUnavailableException("payos-checkout");
            throw new BusinessRuleException("payment.payos_failed", $"payOS did not create the payment link ({reason}).");
        }

        if (options.Value.StaffPaymentsEnabled && FirstCreateMismatch(credentials.ChecksumKey, json, data, checkoutUrl, orderCode, amount) is { } mismatch)
        {
            // Only the name of the failed check is logged, never a value, so an operator can tell a wrong receiving account from a signature problem.
            logger.LogWarning("payOS create response was rejected: {Check}.", mismatch);
            if (mismatch == "account-number")
            {
                // Masked shape only (never the full number), to tell a per-link virtual account from a wrongly pinned account.
                logger.LogWarning("payOS account shape: returned {Returned}, pinned {Pinned}, bin {Bin}, qr account matches returned {QrMatches}.",
                    Shape(Text(data, "accountNumber")), Shape(options.Value.ReceivingAccountNumber), Text(data, "bin") ?? "-",
                    Text(data, "qrCode") is { } qr && Text(data, "accountNumber") is { Length: > 0 } returned && qr.Contains(returned, StringComparison.Ordinal));
            }
            throw new DependencyUnavailableException("verified-payos-checkout");
        }

        // The qrCode field is part of the signed `data`, so it is only trusted after the verification above. It is kept only if it
        // is a VietQR for exactly this amount, receiving account and transfer content; otherwise the attempt simply has no bank QR
        // (a warning without the payload) and the checkout link stays what it always was.
        string? bankQr = null;
        if (options.Value.StaffPaymentsEnabled && Text(data, "qrCode") is { Length: > 0 } qrCode)
        {
            if (PayOsBankQr.TryValidate(qrCode, amount, Text(data, "accountNumber"), Text(data, "bin"), description, out var why)) bankQr = qrCode;
            else logger.LogWarning("payOS bank QR was rejected ({Reason}); the attempt has no bank QR.", why);
        }

        return new GatewayCheckout(checkoutUrl, bankQr);
    }

    private static string Shape(string? value) => string.IsNullOrEmpty(value) ? "empty"
        : $"len={value.Length},digits={value.All(char.IsAsciiDigit)},head={value[..Math.Min(2, value.Length)]},tail={value[^Math.Min(4, value.Length)..]}";
    private string? FirstCreateMismatch(string checksumKey, JsonElement json, JsonElement data, string checkoutUrl, long orderCode, long amount)
    {
        if (!PayOsSignature.VerifyCreateResponse(checksumKey, json)) return "signature";
        if (!PayOs.IsCheckoutUrl(checkoutUrl)) return "checkout-url";
        if (Text(data, "currency") != "VND") return "currency";
        if (!PayOs.IsChannelAccount(Text(data, "accountNumber"), options.Value.ReceivingAccountNumber)) return "account-number";
        if (!data.TryGetProperty("orderCode", out var code) || !code.TryGetInt64(out var actualCode) || actualCode != orderCode) return "order-code";
        if (!data.TryGetProperty("amount", out var value) || !value.TryGetInt64(out var actualAmount) || actualAmount != amount) return "amount";
        return null;
    }

    /// <summary>
    /// Cancels an unpaid link at payOS on staff request. Cash may replace it only when payOS itself reports the link CANCELLED/EXPIRED with
    /// nothing paid, checked before and after the cancel call; anything unclear is <see cref="PayOsCancelOutcome.Unconfirmed"/> and changes nothing.
    /// </summary>
    public async Task<PayOsCancelOutcome> CancelUnpaidAsync(string transactionRef, decimal expectedAmount, CancellationToken ct)
    {
        var credentials = await CredentialsAsync(ct);
        if (credentials is null) return PayOsCancelOutcome.Unconfirmed;
        var orderCode = PayOs.OrderCodeOf(transactionRef);
        var before = await ReadLinkAsync(credentials, orderCode, expectedAmount, ct);
        if (before is not { } first) return PayOsCancelOutcome.Unconfirmed;
        if (first.Paid) return PayOsCancelOutcome.Paid;
        if (first.Inactive) return PayOsCancelOutcome.Cancelled;
        if (first.Status != "PENDING") return PayOsCancelOutcome.Unconfirmed;
        var cancel = await SendAsync(credentials, HttpMethod.Post, $"/v2/payment-requests/{orderCode}/cancel", new { cancellationReason = "AICOS staff: customer pays by cash" }, ct);
        if (cancel is not { } answer || Text(answer, "code") != "00") return PayOsCancelOutcome.Unconfirmed;
        var after = await ReadLinkAsync(credentials, orderCode, expectedAmount, ct);
        return after is not { } second ? PayOsCancelOutcome.Unconfirmed : second.Paid ? PayOsCancelOutcome.Paid : second.Inactive ? PayOsCancelOutcome.Cancelled : PayOsCancelOutcome.Unconfirmed;
    }

    private readonly record struct LinkState(string Status, bool Paid, bool Inactive);
    private async Task<LinkState?> ReadLinkAsync(PayOsCredentials credentials, long orderCode, decimal expectedAmount, CancellationToken ct)
    {
        var answer = await SendAsync(credentials, HttpMethod.Get, $"/v2/payment-requests/{orderCode}", null, ct);
        if (answer is not { } json || Text(json, "code") != "00" || !json.TryGetProperty("data", out var data)) return null;
        if (!data.TryGetProperty("orderCode", out var c) || !c.TryGetInt64(out var code) || code != orderCode
            || !data.TryGetProperty("amount", out var a) || !a.TryGetInt64(out var amount) || amount != decimal.ToInt64(expectedAmount)
            || !data.TryGetProperty("amountPaid", out var p) || !p.TryGetInt64(out var paid)) return null;
        var status = Text(data, "status") ?? "";
        return new LinkState(status, paid > 0 || status is "PAID" or "PROCESSING" or "UNDERPAID", paid == 0 && status is "CANCELLED" or "EXPIRED");
    }

    /// <summary>Reads the payment link. Anything unclear (no answer, still waiting) is Pending, so it never fails a payment by mistake.</summary>
    public Task<GatewayStatus> QueryAsync(Payment payment, CancellationToken ct) => QueryReferenceAsync(payment.TransactionRef, payment.Amount,
        options.Value.StaffPaymentsEnabled || payment.Description.StartsWith("takeaway-payos:v1:", StringComparison.Ordinal), ct);
    public Task<GatewayStatus> QueryBillAsync(string reference, decimal amount, CancellationToken ct) => QueryReferenceAsync(reference, amount, true, ct);
    private async Task<GatewayStatus> QueryReferenceAsync(string transactionRef, decimal expectedAmount, bool strict, CancellationToken ct) =>
        await QueryCodeAsync(PayOs.OrderCodeOf(transactionRef), expectedAmount, strict, ct);

    /// <summary>Asks payOS whether the plan fee link of this order code was paid in full (strict: the code and amount must match).</summary>
    public Task<GatewayStatus> QueryPlanAsync(long orderCode, decimal expectedAmount, CancellationToken ct) =>
        QueryCodeAsync(orderCode, expectedAmount, true, ct);

    private async Task<GatewayStatus> QueryCodeAsync(long orderCode, decimal expectedAmount, bool strict, CancellationToken ct)
    {
        var pending = new GatewayStatus(ProviderState.Pending, null, null);
        var credentials = await CredentialsAsync(ct);
        if (credentials is null)
        {
            return pending;
        }

        var answer = await SendAsync(credentials, HttpMethod.Get, $"/v2/payment-requests/{orderCode}", null, ct);
        if (answer is not { } json || Text(json, "code") != "00" || !json.TryGetProperty("data", out var data))
        {
            return pending;
        }
        if (strict && (!data.TryGetProperty("orderCode", out var actualCode) || !actualCode.TryGetInt64(out var code) || code != orderCode
            || !data.TryGetProperty("amount", out var expected) || !expected.TryGetInt64(out var requestedAmount) || requestedAmount != expectedAmount)) return pending;
        if (strict && data.TryGetProperty("amountPaid", out var received) && received.TryGetInt64(out var receivedAmount)
            && receivedAmount > 0 && receivedAmount != expectedAmount)
            return new GatewayStatus(ProviderState.Pending, null, "payment.amount_mismatch", receivedAmount);

        switch (Text(data, "status"))
        {
            case "PAID" when data.TryGetProperty("amountPaid", out var paid) && paid.TryGetInt64(out var amountPaid) && amountPaid >= decimal.ToInt64(expectedAmount):
                var last = data.TryGetProperty("transactions", out var transactions) && transactions.ValueKind == JsonValueKind.Array && transactions.GetArrayLength() > 0
                    ? transactions[transactions.GetArrayLength() - 1]
                    : (JsonElement?)null;
                var reference = last is { } tx ? Text(tx, "reference") : null;
                var paidAt = last is { } tx2 ? ParseTransactionTime(Text(tx2, "transactionDateTime")) : null;
                return new GatewayStatus(ProviderState.Succeeded, string.IsNullOrEmpty(reference) ? Text(data, "id") : reference, null, amountPaid, paidAt);
            case "CANCELLED":
                return new GatewayStatus(ProviderState.Failed, null, "The customer cancelled the payment on payOS.");
            case "EXPIRED":
                return new GatewayStatus(ProviderState.Failed, null, "The payOS payment link expired.");
            case "FAILED":
                return new GatewayStatus(ProviderState.Failed, null, "payOS reports the payment as failed.");
            default:
                return pending;   // PENDING, PROCESSING, UNDERPAID (the customer sent less: reconciliation shows it)
        }
    }

    /// <summary>payOS writes the bank transaction time in Vietnam time, usually without an offset ("2026-12-22 23:25:01"): such a value is read as UTC+7.</summary>
    public static DateTime? ParseTransactionTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var styles = System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var withOffset) && HasOffset(text))
        {
            return withOffset.UtcDateTime;
        }

        return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, styles, out var local)
            ? DateTime.SpecifyKind(local.AddHours(-7), DateTimeKind.Utc)
            : null;
    }

    private static bool HasOffset(string text) => text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 9;

    public Task<GatewayRefundResult> RefundAsync(Payment payment, decimal amount, string reason, CancellationToken ct) =>
        Task.FromResult(new GatewayRefundResult(
            false, null, "payOS has no refund API: transfer the money back to the customer's account by hand, then record the transfer.", RequiresManualTransfer: true));

    private async Task<PayOsCredentials?> CredentialsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await PayOsCredentials.LoadAsync(scope.ServiceProvider.GetRequiredService<PaymentsDbContext>(), protector, ct);
    }

    /// <summary>Calls payOS with the channel's keys. The answer comes over HTTPS from payOS itself, so it is read without checking its own signature.</summary>
    private async Task<JsonElement?> SendAsync(PayOsCredentials credentials, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, options.Value.ApiUrl.TrimEnd('/') + path);
            request.Headers.Add("x-client-id", credentials.ClientId);
            request.Headers.Add("x-api-key", credentials.ApiKey);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Calling payOS ({Method} {Path}) failed.", method, path);
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;
}
