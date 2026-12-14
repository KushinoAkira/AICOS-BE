using AICOS.KitchenOperations.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Payments.Api.Domain;

namespace AICOS.Services.IntegrationTests;

[Trait("TestLevel", "Unit")]
public sealed class SelectedDomainBehaviorUnitTests
{
    [Theory]
    [InlineData(false, "DineIn", false, true)]
    [InlineData(false, "DineIn", true, false)]
    [InlineData(false, "Takeaway", false, false)]
    [InlineData(true, "Takeaway", true, true)]
    [InlineData(true, "Delivery", false, true)]
    public void Kitchen_ticket_bar_eligibility_follows_payment_and_order_type(
        bool paid,
        string orderType,
        bool payFirst,
        bool expected)
    {
        var ticket = new KitchenTicket(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "TEST-1",
            Guid.NewGuid(),
            null,
            orderType,
            paid,
            payFirst: payFirst);

        ticket.IsEligibleForBar.Should().Be(expected);
    }

    [Fact]
    public void MarkNoShow_records_reason_time_and_refund_decision_for_paid_order()
    {
        var now = DateTime.SpecifyKind(new DateTime(2026, 12, 8, 12, 0, 0), DateTimeKind.Utc);
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), OrderType.Takeaway, now);
        order.MarkAsPaid(PaymentMethod.Cash, "Cash", Guid.NewGuid(), now);

        order.MarkNoShow("  customer did not arrive  ", now, refundRequested: true);

        order.Status.Should().Be(OrderStatus.NoShow);
        order.CancelledReason.Should().Be("No-show: customer did not arrive");
        order.CancelledAtUtc.Should().Be(now);
        order.RefundStatus.Should().Be(AICOS.Ordering.Api.Domain.Enums.RefundStatus.RefundPending);
    }

    [Fact]
    public void MarkNoShow_does_not_request_refund_when_policy_flag_is_false()
    {
        var now = DateTime.UtcNow;
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), OrderType.Takeaway, now);
        order.MarkAsPaid(PaymentMethod.Cash, "Cash", Guid.NewGuid(), now);

        order.MarkNoShow("not collected", now, refundRequested: false);

        order.Status.Should().Be(OrderStatus.NoShow);
        order.RefundStatus.Should().Be(AICOS.Ordering.Api.Domain.Enums.RefundStatus.None);
    }

    [Theory]
    [InlineData(RefundApprover.BranchManager)]
    [InlineData(RefundApprover.BrandAdmin)]
    public void Cancellation_policy_round_trips_configured_values(RefundApprover approver)
    {
        var values = new EffectiveCancellationPolicy(75, 60, 0, 15, false, approver, IsDefault: false);
        var policy = new CancellationPolicy(Guid.NewGuid(), values);

        policy.ToValues().Should().Be(values);

        var replacement = values with { CancelRefundPercent = 25, AutoApproveWithinPolicy = true };
        policy.Apply(replacement);
        policy.ToValues().Should().Be(replacement);
    }
}
