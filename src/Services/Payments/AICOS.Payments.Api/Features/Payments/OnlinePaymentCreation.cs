using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Features.Policies;
using AICOS.Payments.Api.Infrastructure;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Payments.Api.Features.Payments;

/// <summary>Durable online attempt admission, separate from transport validation and cash collection.</summary>
internal static class OnlinePaymentCreation
{
    public static async Task<IResult> CreateAsync(CreatePaymentRequest r, string code, PaymentsDbContext db,
        PaymentProcessor processor, GatewayRegistry gateways, SecretProtector protector, ICurrentUser user,
        IBranchDirectory directory, IOrderDirectory orders, CancellationToken ct, bool singleAttempt = false, PayOsOptions? payOs = null)
    {
        var tenantId = TenantScope.Require(user);
        var outcome = await PaymentOrderLock.RunAsync(db, tenantId, r.OrderId!.Value, async () =>
        {
            db.ChangeTracker.Clear();
            var branchId = await PaymentEndpoints.ResolveBranchAsync(user, directory, r.BranchId, ct);
            if (singleAttempt)
            {
                // A link staff cancelled (payOS confirmed it unpaid) holds no money and is no obligation any more, so it does not stop
                // the cashier from making a new one; every attempt has its own transaction reference and so its own payOS order code.
                var prior = (await db.Payments.Where(p => p.TenantId == tenantId && p.OrderId == r.OrderId).ToListAsync(ct))
                    .Where(p => !p.IsReleased).ToList();
                if (prior.Count != 0)
                {
                    if (prior.Count != 1 || prior[0].BranchId != branchId || prior[0].Amount != r.Amount || prior[0].Method != code || prior[0].RefundedAmount != 0)
                        throw new ConflictException("Reconcile the existing obligation.", "payment.online_pending");
                    return (Payment: prior[0], Created: false, Merchant: (await MerchantResolver.ResolveAsync(db, tenantId, branchId, code, ct))!);
                }
            }
            var tablePayer = user.IsInRole(AicosRoles.Guest) ? user.UserId : null;
            // Where the counter has no verified bill QR (payOS calls back only to a public https address), the cashier takes the table's rounds
            // with one payOS code each, the same way the guests of the table pay them; the table bill is then settled round by round.
            if (tablePayer is null && payOs is not null && code == PaymentProvider.PayOsCode && PaymentAccess.CounterRoles.Any(user.IsInRole)
                && !await PayOsStaffPolicy.AvailableAsync(db, protector, payOs, tenantId, branchId, ct))
                tablePayer = (await orders.GetAsync(r.OrderId!.Value, ct)).TableSessionId;
            var order = await OrderChecks.EnsurePayableAsync(orders, r.OrderId!.Value, branchId, r.Amount!.Value, ct, db.BillEnabled || singleAttempt, tablePayer);
            // Once the cashier has opened the table bill, the guests pay that bill and no longer their rounds one by one.
            if (order.TableSessionId is { } session && session == tablePayer
                && await db.SessionBills.AnyAsync(b => b.TenantId == tenantId && b.SessionId == session && b.Status == "UNPAID", ct))
                throw new ConflictException("The cashier is already collecting this table's bill.", "billing.collecting");
            var merchant = await MerchantResolver.ResolveAsync(db, tenantId, branchId, code!, ct)
                ?? throw new BusinessRuleException("payment.method_unavailable", $"{code} is not available at this branch.");

            var orderId = r.OrderId!.Value;
            var amount = r.Amount!.Value;
            var existing = await db.Payments.Where(p => p.TenantId == tenantId && p.OrderId == orderId).ToListAsync(ct);
            if (existing.Any(p => p.IsPaid))
                throw new ConflictException("This order is already paid.", "payment.already_paid");

            var unresolved = existing.Where(p => p.RequiresReconciliation).ToList();
            var same = unresolved.FirstOrDefault(p => p.Status == PaymentStatus.Pending && p.Method == code
                && p.Amount == amount && p.BranchId == branchId && p.CreatedBy == user.UserId);
            if (same is not null && unresolved.Count == 1)
                return (Payment: same, Created: false, Merchant: merchant);
            if (unresolved.Count != 0)
                throw new ConflictException("Reconcile the existing online attempt before starting another payment.", "payment.online_pending");

            var policy = await CancellationPolicyEndpoints.ForTenantAsync(db, tenantId, ct);
            var payment = new Payment(tenantId, branchId, orderId, amount, code!, string.IsNullOrWhiteSpace(r.Description) ? "AICOS order" : r.Description.Trim());
            var expiresAt = processor.UtcNow.AddMinutes(policy.UnpaidOrderTimeoutMinutes);
            if (order.PaymentDueAtUtc is { } held)
            {
                // A pickup order only holds its slot until this moment. A code that outlived it could be paid after the order is released, so the code
                // never lives longer than the hold, and no code is made once the hold has run out.
                if (held <= processor.UtcNow)
                {
                    throw new BusinessRuleException("payment.order_hold_expired", "The time to pay for this pickup order has run out. Place the order again.");
                }

                expiresAt = expiresAt < held ? expiresAt : held;
            }

            payment.SetCheckout(null, expiresAt);
            db.Payments.Add(payment);
            await db.SaveChangesAsync(ct);
            return (Payment: payment, Created: true, Merchant: merchant);
        }, ct);

        if (!outcome.Created) return Results.Ok(PaymentResponse.From(outcome.Payment));

        // Commit the stable reference BEFORE external I/O. An ambiguous timeout leaves
        // a durable pending attempt; retry must not create another provider transaction.
        var setting = outcome.Merchant.Setting;
        var account = setting?.AccountNumberEncrypted is null ? null : protector.Unprotect(setting.AccountNumberEncrypted);
        GatewayCheckout checkout;
        try
        {
            checkout = await gateways.For(code!).CreatePaymentAsync(
                new GatewayPaymentRequest(outcome.Payment.TransactionRef, outcome.Payment.Amount, outcome.Payment.Description,
                    outcome.Payment.ExpiresAtUtc!.Value, setting?.BankCode, account, setting?.AccountName, setting?.MerchantCode), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new DependencyUnavailableException("payment-provider");
        }
        catch (BusinessRuleException refused) when (refused.Data.Contains(PayOs.RefusedMarker))
        {
            // payOS made no link for this attempt: close it, so it blocks neither a new code nor the cashier.
            await PaymentOrderLock.RunAsync(db, tenantId, outcome.Payment.OrderId, async () =>
            {
                if (db.Database.IsRelational()) await db.Entry(outcome.Payment).ReloadAsync(ct);
                if (outcome.Payment.Status == PaymentStatus.Pending)
                {
                    outcome.Payment.SetProviderState(ProviderState.Failed);
                    outcome.Payment.MarkFailed("payOS refused to create the payment link.");
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct);
            throw;
        }

        await PaymentOrderLock.RunAsync(db, tenantId, outcome.Payment.OrderId, async () =>
        {
            if (db.Database.IsRelational()) await db.Entry(outcome.Payment).ReloadAsync(ct);
            // A webhook may have committed while checkout was in flight. Never reset its state.
            outcome.Payment.SetCheckout(checkout.CheckoutUrl, outcome.Payment.ExpiresAtUtc, checkout.BankQrPayload);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
        return Results.Created($"/api/v1/payments/transactions/{outcome.Payment.Id}", PaymentResponse.From(outcome.Payment));
    }
}
