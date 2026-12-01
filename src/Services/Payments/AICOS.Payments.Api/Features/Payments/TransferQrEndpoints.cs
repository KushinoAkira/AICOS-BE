using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Payments.Api.Infrastructure;
using AICOS.Payments.Api.Persistence;
using Microsoft.Extensions.Options;

namespace AICOS.Payments.Api.Features.Payments;

/// <summary>
/// The fixed (no-amount) bank QR printed on a bill: the customer types the amount, the cashier checks the bank app and then confirms the
/// transfer on the Bill. It exists only where the branch has the payOS channel pinned to its receiving account and a bank BIN is configured.
/// </summary>
public static class TransferQrEndpoints
{
    public static void MapTransferQr(this RouteGroupBuilder api) =>
        api.MapGet("/staff/transfer-qr", ReadAsync).RequireAuthorization(p => p.RequireRole(PaymentAccess.CounterRoles));

    private static async Task<object> ReadAsync(Guid branchId, string? content, PaymentsDbContext db, ICurrentUser user, SecretProtector protector,
        IOptions<PayOsOptions> options, CancellationToken ct)
    {
        BranchAccess.EnsureCanAccess(user, branchId);
        var tenant = TenantScope.Require(user);
        var text = content?.Trim().ToUpperInvariant();
        if (text is not null && (text.Length is 0 or > 25 || text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == ' '))))
            throw new ValidationFailedException("content", "Transfer content: up to 25 letters, digits or spaces.");
        var available = await PayOsStaffPolicy.AvailableAsync(db, protector, options.Value, tenant, branchId, ct);
        var payload = available ? PayOsBankQr.BuildStatic(options.Value.ReceivingBankBin, options.Value.ReceivingAccountNumber, text) : null;
        var tail = options.Value.ReceivingAccountNumber is { Length: >= 4 } a ? a[^4..] : null;
        return new { Available = payload is not null, Payload = payload, Format = payload is null ? null : "VietQR-EMV-static",
            AccountTail = payload is null ? null : tail, Content = payload is null ? null : text };
    }
}