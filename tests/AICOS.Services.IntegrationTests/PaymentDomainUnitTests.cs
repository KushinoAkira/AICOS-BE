using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Payments.Api.Domain;
using AICOS.BuildingBlocks.Exceptions;

namespace AICOS.Services.IntegrationTests;

[Trait("TestLevel", "Unit")]
public sealed class PaymentDomainUnitTests
{
    private static Payment NewPayment(string method = "VietQR", string description = "order") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100_000m, method, description);

    [Fact]
    public void Pending_payment_is_due_at_expiry_boundary_only()
    {
        var payment = NewPayment();
        var expiry = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        payment.SetCheckout("https://checkout.test", expiry);

        payment.IsDue(expiry.AddTicks(-1)).Should().BeFalse();
        payment.IsDue(expiry).Should().BeTrue();
        payment.IsDue(expiry.AddTicks(1)).Should().BeTrue();

        payment.MarkExpired();
        payment.IsDue(expiry.AddDays(1)).Should().BeFalse();
    }

    [Fact]
    public void MarkSucceeded_records_provider_reference_and_paid_time()
    {
        var payment = NewPayment();
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

        payment.MarkSucceeded("provider-123", now);

        payment.Status.Should().Be(PaymentStatus.Succeeded);
        payment.ProviderReference.Should().Be("provider-123");
        payment.PaidAtUtc.Should().Be(now);
        payment.IsPaid.Should().BeTrue();
        payment.IsFinal.Should().BeTrue();
        payment.RequiresReconciliation.Should().BeFalse();
    }

    [Theory]
    [InlineData(PaymentStatus.Expired)]
    [InlineData(PaymentStatus.Cancelled)]
    [InlineData(PaymentStatus.Failed)]
    public void MarkSucceeded_after_local_terminal_state_records_late_payment(PaymentStatus prior)
    {
        var payment = NewPayment();
        var now = DateTime.UtcNow;
        switch (prior)
        {
            case PaymentStatus.Expired: payment.MarkExpired(); break;
            case PaymentStatus.Cancelled: payment.Cancel("cancelled"); break;
            case PaymentStatus.Failed: payment.MarkFailed("failed"); break;
        }

        payment.MarkSucceeded("late-provider-ref", now);

        payment.Status.Should().Be(PaymentStatus.Succeeded);
        payment.PaidLate.Should().BeTrue();
        payment.FailureReason.Should().BeNull();
        payment.ProviderReference.Should().Be("late-provider-ref");
    }

    [Fact]
    public void MarkSucceeded_without_new_reference_keeps_previous_reference()
    {
        var payment = NewPayment();
        var now = DateTime.UtcNow;
        payment.MarkSucceeded("first", now);
        payment.MarkSucceeded(null, now.AddMinutes(1));

        payment.ProviderReference.Should().Be("first");
    }

    [Fact]
    public void Verified_provider_cancel_releases_checkout_and_reconciliation()
    {
        var payment = NewPayment();
        payment.SetCheckout("https://checkout.test", DateTime.UtcNow.AddMinutes(10), "verified-qr");

        payment.ReleaseAfterVerifiedProviderCancel();

        payment.Status.Should().Be(PaymentStatus.Cancelled);
        payment.ProviderState.Should().Be(ProviderState.Failed);
        payment.CheckoutUrl.Should().BeNull();
        payment.BankQrPayload.Should().BeNull();
        payment.IsReleased.Should().BeTrue();
        payment.RequiresReconciliation.Should().BeFalse();
    }

    [Fact]
    public void Failed_unverified_gateway_attempt_still_requires_reconciliation()
    {
        var payment = NewPayment();
        payment.MarkFailed("local error");

        payment.RequiresReconciliation.Should().BeTrue();
    }

    [Fact]
    public void Takeaway_payment_requires_reconciliation_even_after_provider_failure()
    {
        var payment = NewPayment(description: "takeaway-qr:v1:order-1");
        payment.SetProviderState(ProviderState.Failed);
        payment.MarkFailed("provider declined");

        payment.RequiresReconciliation.Should().BeTrue();
    }

    [Fact]
    public void Cash_payment_does_not_require_provider_reconciliation()
    {
        var payment = NewPayment(Payment.CashMethod);

        payment.IsCash.Should().BeTrue();
        payment.RequiresReconciliation.Should().BeFalse();
    }

    [Fact]
    public void Refund_application_tracks_partial_and_full_amounts()
    {
        var payment = NewPayment();

        payment.ApplyRefund(25_000m);
        payment.RefundedAmount.Should().Be(25_000m);
        payment.Refundable.Should().Be(75_000m);
        payment.Status.Should().Be(PaymentStatus.PartiallyRefunded);
        payment.IsPaid.Should().BeTrue();

        payment.ApplyRefund(75_000m);
        payment.Refundable.Should().Be(0m);
        payment.Status.Should().Be(PaymentStatus.Refunded);
    }

    [Fact]
    public void Refund_decisions_record_status_approver_and_time()
    {
        var payment = NewPayment();
        var refund = new PaymentRefund(payment, 20_000m, RefundKind.Cancellation, "customer request", null, true);
        var approver = Guid.NewGuid();
        var at = DateTime.UtcNow;

        refund.AwaitTransfer("approved for manual transfer", approver, at);

        refund.Status.Should().Be(AICOS.Payments.Api.Domain.RefundStatus.AwaitingTransfer);
        refund.DecidedBy.Should().Be(approver);
        refund.DecidedAtUtc.Should().Be(at);
        refund.DecisionNote.Should().Be("approved for manual transfer");
        refund.ToBankAccount.Should().BeFalse();
    }

    [Fact]
    public void Refund_bank_transfer_details_are_trimmed_and_holder_is_uppercase()
    {
        var refund = new PaymentRefund(NewPayment(), 20_000m, RefundKind.Cancellation, "customer request", null, true);

        refund.SendToBankAccount(" Bank ", " 12345 ", " nguyen van a ");

        refund.BankName.Should().Be("Bank");
        refund.BankAccountNumber.Should().Be("12345");
        refund.BankAccountHolder.Should().Be("NGUYEN VAN A");
        refund.ToBankAccount.Should().BeTrue();
    }

    [Fact]
    public void Webhook_resolution_copies_payment_identity_or_nulls()
    {
        var payment = NewPayment();
        var evt = new PaymentWebhookEvent("mock", "event-1", "tx-1", "paid", 100_000m, DateTime.UtcNow);

        evt.Resolve(payment, "applied");
        evt.PaymentId.Should().Be(payment.Id);
        evt.TenantId.Should().Be(payment.TenantId);
        evt.Outcome.Should().Be("applied");

        evt.Resolve(null, "unknown_payment");
        evt.PaymentId.Should().BeNull();
        evt.TenantId.Should().BeNull();
        evt.Outcome.Should().Be("unknown_payment");
    }

    [Theory]
    [InlineData(8)]
    [InlineData(80)]
    public void Idempotency_key_accepts_inclusive_length_boundaries(int length)
    {
        QrCheckoutIdempotency.ValidateKey(new string('x', length));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(81)]
    public void Idempotency_key_rejects_values_outside_length_boundaries(int length)
    {
        var error = Assert.Throws<ValidationFailedException>(
            () => QrCheckoutIdempotency.ValidateKey(new string('x', length)));

        error.Errors.Should().ContainKey(QrCheckoutIdempotency.Header);
    }

    [Fact]
    public void Stored_idempotency_key_is_stable_and_session_scoped()
    {
        var session = Guid.NewGuid();
        var first = QrCheckoutIdempotency.StoredKey(session, "request-1");

        first.Should().Be(QrCheckoutIdempotency.StoredKey(session, "request-1"));
        first.Should().NotBe(QrCheckoutIdempotency.StoredKey(Guid.NewGuid(), "request-1"));
        first.Should().StartWith("qr:").And.HaveLength(35);
    }

    [Fact]
    public void EnsureSame_compares_normalized_order_notes()
    {
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), AICOS.Ordering.Api.Domain.Enums.OrderType.Takeaway,
            DateTime.UtcNow, note: "  no ice  ");
        var request = new QrCheckoutRequest("no ice");

        QrCheckoutIdempotency.EnsureSame(order, request);

        var changed = request with { Note = "extra ice" };
        var error = Assert.Throws<ConflictException>(() => QrCheckoutIdempotency.EnsureSame(order, changed));
        error.ErrorCode.Should().Be("qr.request_key_conflict");
    }
}
