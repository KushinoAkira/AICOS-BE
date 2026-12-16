using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Features.Payments;
using AICOS.Payments.Api.Infrastructure;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.Payments.Api.Features.SessionBilling;

public sealed class BillPayOsService(PaymentsDbContext db, BillLedgerService ledger, BillWebhookReceiver receiver,
    PayOsGateway gateway, IOptions<PayOsOptions> options)
{
    private async Task<BillAttempt?> FindAsync(long code, CancellationToken ct)
    {
        var prefix = PayOs.BillReferencePrefixOf(code);
        if (prefix is null) return null;
        var rows = await db.BillAttempts.AsNoTracking().Where(x => x.Provider == PaymentProvider.PayOsCode && x.TransactionRef.StartsWith(prefix))
            .OrderBy(x => x.Id).Take(2).ToListAsync(ct);
        if (rows.Count > 1) throw new ConflictException("Ambiguous bank reference requires reconciliation.", "payment.reference_conflict");
        return rows.SingleOrDefault();
    }

    // Called only after PayOsEndpoints verifies the provider's original HMAC payload.
    internal async Task<object> ReceiveVerifiedAsync(JsonElement body, CancellationToken ct)
    {
        var data = body.GetProperty("data");
        var code = data.GetProperty("orderCode").GetInt64();
        var attempt = await FindAsync(code, ct);
        if (attempt is null) return new { Outcome = "unknown_bill_payment", Duplicate = false };
        if (!PayOsStaffPolicy.MatchesChannel(options.Value, attempt.TenantId))
            throw new UnauthorizedException("The configured payOS channel does not own this bill.", "webhook.channel_mismatch");
        if (data.GetProperty("code").GetString() != "00") return new { Outcome = "ignored_not_paid", Duplicate = false };
        var amount = data.GetProperty("amount").GetInt64();
        var reference = data.GetProperty("reference").GetString();
        if (amount <= 0 || string.IsNullOrWhiteSpace(reference) || reference.Length > 128)
            throw new ValidationFailedException("receipt", "Invalid payOS receipt identity.");
        var issue = data.GetProperty("currency").GetString() != "VND" ? "CURRENCY_MISMATCH"
            : !PayOs.IsChannelAccount(data.GetProperty("accountNumber").GetString(), options.Value.ReceivingAccountNumber) ? "RECEIVER_MISMATCH" : null;
        return await receiver.ApplyVerifiedPayOsAsync(new("payos:" + code + ":" + BillIdentityHash(reference),
            attempt.TransactionRef, "success", amount, reference, null), issue, ct);
    }

    public async Task<BillView> QueryAsync(Guid billId, Guid paymentId, ICurrentUser user, CancellationToken ct)
    {
        var bill = await ledger.LoadAsync(billId, user, ct);
        if (!PayOsStaffPolicy.MatchesChannel(options.Value, bill.TenantId)) throw new DependencyUnavailableException("payos-channel");
        var attempt = await db.BillAttempts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId && x.BillId == billId
            && x.TenantId == bill.TenantId && x.Provider == PaymentProvider.PayOsCode, ct) ?? throw new NotFoundException("Bill payment", paymentId);
        var result = await gateway.QueryBillAsync(attempt.TransactionRef, attempt.Amount, ct);
        if (result.FailureReason == "payment.amount_mismatch")
            await receiver.ApplyVerifiedPayOsAsync(new("query-mismatch:" + attempt.Id + ":" + result.ReceivedAmount, attempt.TransactionRef,
                "success", result.ReceivedAmount, null, null), "AMOUNT_MISMATCH", ct);
        else if (result.State == ProviderState.Succeeded && result.ReceivedAmount == attempt.Amount && result.ProviderReference is { Length: > 0 and <= 128 })
            await receiver.ApplyVerifiedPayOsAsync(new("query-paid:" + attempt.Id + ":" + BillIdentityHash(result.ProviderReference),
                attempt.TransactionRef, "success", attempt.Amount, result.ProviderReference, null), null, ct);
        else if (result.State == ProviderState.Failed)
        {
            await receiver.ApplyVerifiedPayOsAsync(new("query-failed:" + attempt.Id, attempt.TransactionRef,
                "failed", attempt.Amount, null, null), null, ct);
            // payOS itself says this link was cancelled, expired or failed, so no money can reach it any more: let the bill be collected
            // another way instead of leaving the table stuck behind a QR nobody can pay or cancel.
            await ReleaseFailedAsync(billId, attempt.Id, user, ct);
        }
        return await ledger.GetByIdAsync(billId, user, false, ct);
    }

    /// <summary>Marks a payOS attempt that payOS reported as failed (and that holds no money) as released, as the staff cancel does for a pending one.</summary>
    private async Task ReleaseFailedAsync(Guid billId, Guid paymentId, ICurrentUser user, CancellationToken ct) =>
        await BillLock.RunAsync(db, billId, async () =>
        {
            db.ChangeTracker.Clear();
            var row = await db.BillAttempts.SingleAsync(x => x.Id == paymentId && x.BillId == billId, ct);
            var current = await db.SessionBills.SingleAsync(x => x.Id == billId, ct);
            // An attempt that never got a link or QR does not block the bill at all (see BillLedgerService), so it is left as it is.
            var hadLink = row.CheckoutUrl is not null || row.BankQrPayload is not null;
            if (hadLink && row.Provider == PaymentProvider.PayOsCode && row.Status == "FAILED" && !row.IsReleased && current.Status == "UNPAID" && !current.NeedsReconciliation)
            {
                row.ProviderReference = BillAttempt.ReleasedMarker; row.CheckoutUrl = null; row.BankQrPayload = null;
                current.Version++;
                ledger.AddJournal(current, "QR_RELEASED", new { row.Id, by = user.UserId, reason = "payos-reported-failed" }, DateTime.UtcNow);
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct);

    /// <summary>
    /// Staff cancel an unpaid payOS QR so the bill can be collected another way. Only when payOS itself confirms the link is cancelled with nothing
    /// paid; money that arrived is recorded by the normal query and the cancel is refused. Anything unclear changes nothing.
    /// </summary>
    public async Task<BillView> CancelAsync(Guid billId, Guid paymentId, ICurrentUser user, CancellationToken ct)
    {
        var bill = await ledger.LoadAsync(billId, user, ct);
        if (!PayOsStaffPolicy.MatchesChannel(options.Value, bill.TenantId)) throw new DependencyUnavailableException("payos-channel");
        var attempt = await db.BillAttempts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId && x.BillId == billId
            && x.TenantId == bill.TenantId && x.Provider == PaymentProvider.PayOsCode, ct) ?? throw new NotFoundException("Bill payment", paymentId);
        if (attempt.IsReleased) return await ledger.GetByIdAsync(billId, user, false, ct);
        if (attempt.Status != "PENDING" || bill.Status != "UNPAID" || bill.NeedsReconciliation)
            throw new ConflictException("Chỉ hủy được mã QR payOS đang chờ của hóa đơn chưa thanh toán.", "payment.payos_not_cancellable");
        var outcome = await gateway.CancelUnpaidAsync(attempt.TransactionRef, attempt.Amount, ct);
        if (outcome == PayOsCancelOutcome.Paid)
        {
            await QueryAsync(billId, paymentId, user, ct);   // record the money that arrived
            throw new ConflictException("payOS đã nhận tiền cho mã QR này nên không thể hủy. Kiểm tra lại hóa đơn.", "payment.payos_paid");
        }
        if (outcome != PayOsCancelOutcome.Cancelled)
            throw new ConflictException("payOS chưa xác nhận hủy mã QR. Thử lại sau ít giây.", "payment.payos_cancel_unconfirmed");
        await BillLock.RunAsync(db, billId, async () =>
        {
            db.ChangeTracker.Clear();
            var row = await db.BillAttempts.SingleAsync(x => x.Id == paymentId && x.BillId == billId, ct);
            var current = await db.SessionBills.SingleAsync(x => x.Id == billId, ct);
            if (row.Status == "PENDING" && current.Status == "UNPAID" && !current.NeedsReconciliation)
            {
                row.Status = "FAILED"; row.ProviderReference = BillAttempt.ReleasedMarker; row.CheckoutUrl = null; row.BankQrPayload = null;
                current.Version++;
                ledger.AddJournal(current, "QR_RELEASED", new { row.Id, by = user.UserId }, DateTime.UtcNow);
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct);
        return await ledger.GetByIdAsync(billId, user, false, ct);
    }

    /// <summary>
    /// Before cash or transfer is collected: a payOS QR still waiting on this bill is cancelled at payOS first, so the guest cannot pay it afterwards.
    /// If payOS reports money, it is recorded and the collection is refused.
    /// </summary>
    public async Task ReleasePendingAsync(Guid billId, ICurrentUser user, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var pending = await db.BillAttempts.AsNoTracking().Where(x => x.BillId == billId && x.TenantId == tenant
            && x.Provider == PaymentProvider.PayOsCode && x.Status == "PENDING").Select(x => x.Id).ToListAsync(ct);
        foreach (var id in pending) await CancelAsync(billId, id, user, ct);
    }

    internal async Task<(Guid BillId, string Status)?> ReturnAsync(long code, CancellationToken ct)
    {
        var attempt = await FindAsync(code, ct);
        if (attempt is null) return null;
        var bill = await db.SessionBills.AsNoTracking().SingleAsync(x => x.Id == attempt.BillId, ct);
        var view = await ledger.ViewAsync(bill, ct);
        return (bill.Id, view.NeedsReconciliation ? "REVIEW" : view.Status);
    }

    private static string BillIdentityHash(string value) => AICOS.Contracts.Billing.BillIdentity.Hash(value)[..48];
}
