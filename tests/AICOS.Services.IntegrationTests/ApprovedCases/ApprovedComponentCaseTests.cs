using AICOS.BuildingBlocks.Exceptions;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

public sealed class ApprovedComponentCaseTests
{
    private static readonly DateTime Now = new(2026, 10, 26, 3, 0, 0, DateTimeKind.Utc);

    private static Order NewOrder()
    {
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), OrderType.Takeaway, Now);
        order.AddItem(Guid.NewGuid(), "Latte", 45_000, 1);
        return order;
    }

    [Fact(DisplayName = "TC-029 customer cancel around the slot lock moment")]
    public void Tc029()
    {
        var lockedAt = Now.AddMinutes(30);
        var order = NewOrder();

        order.Invoking(o => o.EnsureCustomerCanCancel(lockedAt.AddTicks(-1), lockedAt)).Should().NotThrow();
        order.Invoking(o => o.EnsureCustomerCanCancel(lockedAt, lockedAt)).Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("order.pickup_locked");
        order.Invoking(o => o.EnsureCustomerCanCancel(lockedAt.AddSeconds(1), lockedAt)).Should().Throw<BusinessRuleException>()
            .Which.ErrorCode.Should().Be("order.pickup_locked");
    }

    [Fact(DisplayName = "TC-030 customer cannot cancel a started or cancelled order")]
    public void Tc030()
    {
        var preparing = NewOrder();
        preparing.MarkAsPreparing();
        var ready = NewOrder();
        ready.MarkAsReady(Now);
        var cancelled = NewOrder();
        cancelled.CancelOrder("x", Now);

        foreach (var order in new[] { preparing, ready })
        {
            var before = order.Status;
            order.Invoking(o => o.EnsureCustomerCanCancel(Now, null)).Should().Throw<BusinessRuleException>()
                .Which.ErrorCode.Should().Be("order.cannot_cancel_now");
            order.Status.Should().Be(before);
        }

        cancelled.Invoking(o => o.EnsureCustomerCanCancel(Now, null)).Should().Throw<ConflictException>()
            .Which.ErrorCode.Should().Be("order.already_cancelled");
        cancelled.Status.Should().Be(OrderStatus.Cancelled);
    }
}
