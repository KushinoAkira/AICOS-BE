using AICOS.Contracts.Serving;
using AICOS.KitchenOperations.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Features.Fulfillment;
using AICOS.Ordering.Api.Features.OrderCancellation;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Features.Payroll;
using ConflictException = AICOS.BuildingBlocks.Exceptions.ConflictException;
using BusinessRuleException = AICOS.BuildingBlocks.Exceptions.BusinessRuleException;
using ValidationFailedException = AICOS.BuildingBlocks.Exceptions.ValidationFailedException;
using OrderType = AICOS.Ordering.Api.Domain.Enums.OrderType;
using OrderStatus = AICOS.Ordering.Api.Domain.Enums.OrderStatus;
using OrderRefundStatus = AICOS.Ordering.Api.Domain.Enums.RefundStatus;
using OrderPaymentMethod = AICOS.Ordering.Api.Domain.Enums.PaymentMethod;
using PaymentStatus = AICOS.Payments.Api.Domain.PaymentStatus;

namespace AICOS.Services.IntegrationTests;

// Cases whose requirement oracle was not settled (C-08..C-13).
// Oracle: CURRENT SOURCE BEHAVIOUR. A pass means the code behaves as observed, not that the requirement is met.
[Trait("TestLevel", "Unit")]
public sealed class PendingOracleCaseTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 7);

    private static Order NewOrder(OrderType type = OrderType.Takeaway, Guid? cashier = null, string? note = "no ice")
    {
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), type, Now, cashierId: cashier, note: note);
        order.AddItem(Guid.NewGuid(), "Latte", 55_000, 2);
        order.AddItem(Guid.NewGuid(), "Mocha", 60_000, 1);
        return order;
    }

    [Fact(DisplayName = "BE-QR-006 [A] a changed order note under a reused key conflicts")]
    public void Qr006() =>
        Assert.Throws<ConflictException>(() => QrCheckoutIdempotency.EnsureSame(NewOrder(), new QrCheckoutRequest("extra ice")))
            .ErrorCode.Should().Be("qr.request_key_conflict");

    [Fact(DisplayName = "BE-SIG-004 [B] null or empty signature fails; fraction of the amount is not signed")]
    public void Sig004()
    {
        WebhookSignature.Verify("s", "e", "t", "paid", 100_000m, null).Should().BeFalse();
        WebhookSignature.Verify("s", "e", "t", "paid", 100_000m, " ").Should().BeFalse();
        var signature = WebhookSignature.Compute("s", "e", "t", "paid", 100_000m);
        WebhookSignature.Compute("s", "e", "t", "paid", 100_000.00m).Should().Be(signature);
        WebhookSignature.Compute("s", "e", "t", "paid", 100_000.9m).Should().Be(signature);
        WebhookSignature.Verify("s", "e", "t", "paid", 100_000m, $" {signature.ToUpperInvariant()} ").Should().BeTrue();
    }

    [Fact(DisplayName = "BE-ORD-003 [B] a material change alters the fingerprint")]
    public void Ord003()
    {
        var order = NewOrder();
        var before = OrderCancellationRules.Fingerprint(order);
        order.AddItem(Guid.NewGuid(), "Tea", 30_000, 1);
        OrderCancellationRules.Fingerprint(order).Should().NotBe(before);
    }

    [Fact(DisplayName = "BE-ORD-006 [A] an unknown line or wrong quantity is invalid")]
    public void Ord006()
    {
        var order = NewOrder();
        var line = order.Items.First().Id;
        OrderCancellationRules.LinesBlocked(order, [(Guid.NewGuid(), 1)]).Should().Be("order.cancel_lines_invalid");
        OrderCancellationRules.LinesBlocked(order, [(line, 0)]).Should().Be("order.cancel_lines_invalid");
        OrderCancellationRules.LinesBlocked(order, [(line, 99)]).Should().Be("order.cancel_lines_invalid");
        OrderCancellationRules.LinesBlocked(order, []).Should().Be("order.cancel_lines_invalid");
    }

    private static FulfillmentSnapshot Snapshot(long version) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), version, new string('A', 64), 3, 2, 1, 0, 0, 0, 0, null);

    [Fact(DisplayName = "BE-ORD-009 [B] older snapshot is superseded, same version with other content conflicts")]
    public void Ord009()
    {
        var projection = new OrderFulfillmentProjection();
        var current = Snapshot(2);
        projection.Apply(current, Now);
        projection.Apply(current with { Version = 1 }, Now).Should().Be(SnapshotOutcome.Superseded);
        Assert.Throws<ConflictException>(() => projection.Apply(current with { Waiting = 1, Served = 1 }, Now))
            .ErrorCode.Should().Be("fulfillment.version_conflict");
        projection.SourceVersion.Should().Be(2);
    }

    [Fact(DisplayName = "BE-ORD-010 [A] an invalid snapshot is rejected by the guard")]
    public void Ord010()
    {
        var projection = new OrderFulfillmentProjection();
        Assert.Throws<ValidationFailedException>(() => projection.Apply(Snapshot(0), Now));
        Assert.Throws<ValidationFailedException>(() => projection.Apply(Snapshot(1) with { ManifestHash = "x" }, Now));
        Assert.Throws<ValidationFailedException>(() => projection.Apply(Snapshot(1) with { TicketId = Guid.Empty }, Now));
        projection.SourceVersion.Should().Be(0);
    }

    private static Payment NewPayment() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100_000, "Mock", "order");

    [Fact(DisplayName = "BE-PAY-001 [N] MarkSucceeded from Pending")]
    public void Pay001()
    {
        var p = NewPayment();
        p.MarkSucceeded("ref-1", Now);
        (p.Status, p.ProviderReference, p.PaidAtUtc, p.PaidLate).Should().Be((PaymentStatus.Succeeded, "ref-1", Now, false));
    }

    [Fact(DisplayName = "BE-PAY-002 [N] MarkFailed from Pending")]
    public void Pay002()
    {
        var p = NewPayment();
        p.MarkFailed("declined");
        (p.Status, p.FailureReason).Should().Be((PaymentStatus.Failed, "declined"));
    }

    [Fact(DisplayName = "BE-PAY-003 [N] MarkExpired from Pending")]
    public void Pay003()
    {
        var p = NewPayment();
        p.MarkExpired();
        p.Status.Should().Be(PaymentStatus.Expired);
    }

    [Fact(DisplayName = "BE-PAY-004 [N] Cancel from Pending")]
    public void Pay004()
    {
        var p = NewPayment();
        p.Cancel("by staff");
        (p.Status, p.FailureReason).Should().Be((PaymentStatus.Cancelled, "by staff"));
    }

    [Fact(DisplayName = "BE-PAY-005 [A] MarkSucceeded after a terminal state records a late payment")]
    public void Pay005()
    {
        var p = NewPayment();
        p.MarkExpired();
        p.MarkSucceeded("ref-2", Now);
        (p.Status, p.PaidLate).Should().Be((PaymentStatus.Succeeded, true));
    }

    private static Payment Succeeded()
    {
        var p = NewPayment();
        p.MarkSucceeded("ref", Now);
        return p;
    }

    [Fact(DisplayName = "BE-PAY-006 [A] MarkFailed after Succeeded has no domain guard")]
    public void Pay006()
    {
        var p = Succeeded();
        p.MarkFailed("late failure");
        p.Status.Should().Be(PaymentStatus.Failed);
    }

    [Fact(DisplayName = "BE-PAY-007 [A] MarkExpired after Succeeded has no domain guard")]
    public void Pay007()
    {
        var p = Succeeded();
        p.MarkExpired();
        p.Status.Should().Be(PaymentStatus.Expired);
    }

    [Fact(DisplayName = "BE-PAY-008 [A] Cancel after Succeeded has no domain guard")]
    public void Pay008()
    {
        var p = Succeeded();
        p.Cancel("late cancel");
        p.Status.Should().Be(PaymentStatus.Cancelled);
    }

    private static readonly PayRule Rules = new(Guid.NewGuid(), 300_000, 30_000, 40_000, 8, 1.5m);

    private static Employee Staff(ContractType contract) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Unit Staff", "Barista", null, null, contract);

    private static ShiftAssignment Worked(double hours, bool approve = true, bool replacement = false)
    {
        var start = new TimeOnly(6, 0);
        var record = replacement
            ? new ShiftAssignment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Day, start, start.AddHours(hours), Guid.NewGuid())
            : new ShiftAssignment(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                new WorkShift(Guid.NewGuid(), Guid.NewGuid(), "S", start, start.AddHours(hours)), Day);
        var checkIn = Day.ToDateTime(start, DateTimeKind.Utc);
        record.CheckIn(checkIn);
        record.CheckOut(checkIn.AddHours(hours));
        if (approve) record.ApproveAsRecorded(null, null, Now);
        return record;
    }

    private static PayrollLine Pay(ContractType contract, ShiftAssignment record, decimal adjustments = 0) =>
        PayrollCalculator.Calculate(Staff(contract), [record], Rules, _ => true, adjustments);

    [Fact(DisplayName = "BE-PAYROLL-001 [N] one full-time workday is paid at the day rate")]
    public void Payroll001()
    {
        var line = Pay(ContractType.FullTime, Worked(8));
        (line.WorkedDays, line.BasePay, line.OvertimePay, line.TotalPay).Should().Be((1, 300_000m, 0m, 300_000m));
    }

    [Fact(DisplayName = "BE-PAYROLL-002 [N] part-time hours below the threshold are regular pay")]
    public void Payroll002()
    {
        var line = Pay(ContractType.PartTime, Worked(5));
        (line.RegularHours, line.OvertimeHours, line.BasePay).Should().Be((5d, 0d, 150_000m));
    }

    [Fact(DisplayName = "BE-PAYROLL-003 [B] hours above 8 are paid at the normal rate, there is no overtime")]
    public void Payroll003()
    {
        Pay(ContractType.PartTime, Worked(8)).OvertimeHours.Should().Be(0);
        var line = Pay(ContractType.PartTime, Worked(8.5));
        (line.RegularHours, line.OvertimeHours, line.OvertimePay, line.BasePay).Should().Be((8.5d, 0d, 0m, 255_000m));
    }

    [Fact(DisplayName = "BE-PAYROLL-004 [N] a replacement shift is paid at the replacement rate")]
    public void Payroll004()
    {
        var line = Pay(ContractType.FullTime, Worked(4, replacement: true));
        (line.WorkedDays, line.ReplacementHours, line.ReplacementPay, line.TotalPay).Should().Be((0, 4d, 160_000m, 160_000m));
    }

    [Fact(DisplayName = "BE-PAYROLL-005 [N] an adjustment is reflected in the line and the total")]
    public void Payroll005()
    {
        var line = Pay(ContractType.PartTime, Worked(5), -20_000);
        (line.Adjustments, line.TotalPay).Should().Be((-20_000m, 130_000m));
    }

    [Fact(DisplayName = "BE-PAYROLL-006 [A] unreviewed records are not paid and count only when ended")]
    public void Payroll006()
    {
        var record = Worked(5, approve: false);
        var ended = PayrollCalculator.Calculate(Staff(ContractType.PartTime), [record], Rules, _ => true);
        var open = PayrollCalculator.Calculate(Staff(ContractType.PartTime), [record], Rules, _ => false);
        (ended.TotalPay, ended.UnreviewedRecords, open.UnreviewedRecords).Should().Be((0m, 1, 0));
    }

    private static Order TableOrder(Guid? cashier = null)
    {
        var order = NewOrder(OrderType.DineIn, cashier);
        order.AttachToTableSession(Guid.NewGuid());
        return order;
    }

    [Fact(DisplayName = "BE-DINE-001 [N] PayFirst for a guest table order")]
    public void Dine001() => TableOrder().PayFirst.Should().BeTrue();

    [Theory(DisplayName = "BE-DINE-002 [B] PayFirst decision table")]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    public void Dine002(bool session, bool cashier, bool billLater, bool expected)
    {
        var order = NewOrder(OrderType.DineIn, cashier ? Guid.NewGuid() : null);
        if (session) order.AttachToTableSession(Guid.NewGuid());
        if (billLater) order.MarkGuestBillLater();
        order.PayFirst.Should().Be(expected);
    }

    [Fact(DisplayName = "BE-DINE-003 [N] MarkGuestBillLater on a guest table order sets the flag")]
    public void Dine003()
    {
        var order = TableOrder();
        order.MarkGuestBillLater();
        (order.GuestBillLater, order.PayFirst).Should().Be((true, false));
    }

    [Fact(DisplayName = "BE-DINE-004 [A] MarkGuestBillLater without a session or with a cashier conflicts")]
    public void Dine004()
    {
        Assert.Throws<ConflictException>(() => NewOrder().MarkGuestBillLater()).ErrorCode.Should().Be("order.not_guest_table_order");
        var keyed = TableOrder(Guid.NewGuid());
        Assert.Throws<ConflictException>(() => keyed.MarkGuestBillLater());
        keyed.GuestBillLater.Should().BeFalse();
    }

    private static KitchenTicket Ticket(bool paid, string? type, bool payFirst) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "T-1", Guid.NewGuid(), null, type!, paid, payFirst: payFirst);

    [Fact(DisplayName = "BE-DINE-005 [N] a paid ticket is eligible for any order type")]
    public void Dine005()
    {
        foreach (var type in new[] { "DineIn", "Takeaway", "Delivery" })
            Ticket(true, type, true).IsEligibleForBar.Should().BeTrue();
    }

    [Fact(DisplayName = "BE-DINE-006 [N] unpaid dine-in without pay-first is eligible")]
    public void Dine006() => Ticket(false, "DineIn", false).IsEligibleForBar.Should().BeTrue();

    [Fact(DisplayName = "BE-DINE-007 [A] unpaid takeaway or pay-first dine-in is not eligible")]
    public void Dine007()
    {
        Ticket(false, "Takeaway", false).IsEligibleForBar.Should().BeFalse();
        Ticket(false, "DineIn", true).IsEligibleForBar.Should().BeFalse();
    }

    [Fact(DisplayName = "BE-DINE-008 [B] DineIn is case-insensitive; a null type is outside the non-null contract")]
    public void Dine008()
    {
        Ticket(false, "dinein", false).IsEligibleForBar.Should().BeTrue();
        Ticket(false, "DINEIN", false).IsEligibleForBar.Should().BeTrue();
        Ticket(true, null, false).IsEligibleForBar.Should().BeTrue();
        Assert.Throws<NullReferenceException>(() => Ticket(false, null, false).IsEligibleForBar);
    }

    private static Order PaidOrder()
    {
        var order = NewOrder();
        order.MarkAsPaid(OrderPaymentMethod.Cash, "Cash", Guid.NewGuid(), Now);
        return order;
    }

    [Fact(DisplayName = "BE-NOSHOW-001 [N] MarkNoShow records reason, time and refund request")]
    public void Noshow001()
    {
        var order = PaidOrder();
        order.MarkNoShow(" not collected ", Now, refundRequested: false);
        (order.Status, order.CancelledReason, order.CancelledAtUtc, order.RefundStatus)
            .Should().Be((OrderStatus.NoShow, "No-show: not collected", Now, OrderRefundStatus.None));
    }

    [Fact(DisplayName = "BE-NOSHOW-002 [A] the guard refuses a closed order; the transition accepts an empty reason")]
    public void Noshow002()
    {
        var order = PaidOrder();
        order.MarkNoShow("", Now, refundRequested: false);
        order.CancelledReason.Should().Be("No-show: ");
        Assert.Throws<ConflictException>(() => order.EnsureCanBeMarkedNoShow(Now, Now)).ErrorCode.Should().Be("order.already_cancelled");
    }

    [Fact(DisplayName = "BE-NOSHOW-003 [B] with a 60 minute due time: refused at 59:59, allowed at 60:00 and 60:01")]
    public void Noshow003()
    {
        var order = PaidOrder();
        var due = Now.AddMinutes(60);
        Assert.Throws<BusinessRuleException>(() => order.EnsureCanBeMarkedNoShow(due.AddSeconds(-1), due));
        FluentActions.Invoking(() => order.EnsureCanBeMarkedNoShow(due, due)).Should().NotThrow();
        FluentActions.Invoking(() => order.EnsureCanBeMarkedNoShow(due.AddSeconds(1), due)).Should().NotThrow();
    }

    private static readonly EffectiveCancellationPolicy Policy = new(75, 60, 10, 20, false, RefundApprover.BrandAdmin, IsDefault: false);

    [Fact(DisplayName = "BE-REFUND-POLICY-001 [N] Apply stores every value")]
    public void Refund001()
    {
        var p = new CancellationPolicy(Guid.NewGuid(), EffectiveCancellationPolicy.Defaults);
        p.Apply(Policy);
        (p.CancelRefundPercent, p.NoShowAfterMinutes, p.NoShowRefundPercent, p.UnpaidOrderTimeoutMinutes, p.AutoApproveWithinPolicy, p.ExceptionApprover)
            .Should().Be((75, 60, 10, 20, false, RefundApprover.BrandAdmin));
    }

    [Fact(DisplayName = "BE-REFUND-POLICY-002 [N] ToValues projects every value")]
    public void Refund002() => new CancellationPolicy(Guid.NewGuid(), Policy).ToValues().Should().Be(Policy);

    [Theory(DisplayName = "BE-REFUND-POLICY-003 [B] each approver with zero values")]
    [InlineData(RefundApprover.BranchManager)]
    [InlineData(RefundApprover.BrandAdmin)]
    public void Refund003(RefundApprover approver)
    {
        var zero = new EffectiveCancellationPolicy(0, 0, 0, 0, false, approver, IsDefault: false);
        new CancellationPolicy(Guid.NewGuid(), zero).ToValues().Should().Be(zero);
    }

    [Fact(DisplayName = "BE-REFUND-POLICY-004 [A] values are non-nullable; a null policy is rejected")]
    public void Refund004() =>
        Assert.Throws<NullReferenceException>(() => new CancellationPolicy(Guid.NewGuid(), null!));
}
