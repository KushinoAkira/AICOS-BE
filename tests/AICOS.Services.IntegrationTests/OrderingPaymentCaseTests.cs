using AICOS.Contracts.Serving;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Fulfillment;
using AICOS.Ordering.Api.Features.OrderCancellation;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Payments.Api.Infrastructure;
using Microsoft.AspNetCore.Http;
using ValidationFailedException = AICOS.BuildingBlocks.Exceptions.ValidationFailedException;

namespace AICOS.Services.IntegrationTests;

// Approved Test Case IDs BE-QR-001..005, BE-SIG-001..003, BE-ORD-001/002/004/005/007/008. Oracle: SOURCE CONTRACT.
// BE-QR-006, BE-SIG-004, BE-ORD-003/006/009/010 are NEEDS_CLARIFICATION and are not asserted.
[Trait("TestLevel", "Unit")]
public sealed class OrderingPaymentCaseTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);

    private static Order NewOrder()
    {
        var order = new Order(Guid.NewGuid(), Guid.NewGuid(), OrderType.Takeaway, Now, note: "no ice");
        order.AddItem(Guid.NewGuid(), "Latte", 55_000, 2);
        order.AddItem(Guid.NewGuid(), "Mocha", 60_000, 1);
        return order;
    }

    [Fact(DisplayName = "BE-QR-001 [N] RequestKey without the header is null")]
    public void Qr001() => QrCheckoutIdempotency.RequestKey(new DefaultHttpContext()).Should().BeNull();

    [Theory(DisplayName = "BE-QR-002 [N] ValidateKey accepts 8 and 80 characters")]
    [InlineData(8)]
    [InlineData(80)]
    public void Qr002(int length) =>
        FluentActions.Invoking(() => QrCheckoutIdempotency.ValidateKey(new string('k', length))).Should().NotThrow();

    [Theory(DisplayName = "BE-QR-003 [B] ValidateKey rejects 7 and 81 characters")]
    [InlineData(7)]
    [InlineData(81)]
    public void Qr003(int length) =>
        Assert.Throws<ValidationFailedException>(() => QrCheckoutIdempotency.ValidateKey(new string('k', length)));

    [Fact(DisplayName = "BE-QR-004 [N] StoredKey is stable per session and differs between sessions")]
    public void Qr004()
    {
        var session = Guid.NewGuid();
        var stored = QrCheckoutIdempotency.StoredKey(session, "request-key");
        QrCheckoutIdempotency.StoredKey(session, "request-key").Should().Be(stored);
        QrCheckoutIdempotency.StoredKey(Guid.NewGuid(), "request-key").Should().NotBe(stored);
    }

    [Fact(DisplayName = "BE-QR-005 [N] EnsureSame accepts an equivalent normalized note")]
    public void Qr005() =>
        FluentActions.Invoking(() => QrCheckoutIdempotency.EnsureSame(NewOrder(), new QrCheckoutRequest("  no ice "))).Should().NotThrow();

    private static string Sign() => WebhookSignature.Compute("unit-secret", "evt-1", "tx-1", "paid", 100_000m);
    private static bool Verify(string signature) => WebhookSignature.Verify("unit-secret", "evt-1", "tx-1", "paid", 100_000m, signature);

    [Fact(DisplayName = "BE-SIG-001 [N] the same values and key give the same signature")]
    public void Sig001() => Sign().Should().Be(Sign()).And.MatchRegex("^[0-9a-f]{64}$");

    [Fact(DisplayName = "BE-SIG-002 [N] a computed signature verifies for the same inputs")]
    public void Sig002() => Verify(Sign()).Should().BeTrue();

    [Fact(DisplayName = "BE-SIG-003 [A] an altered signature does not verify")]
    public void Sig003()
    {
        var signature = Sign();
        Verify((signature[0] == '0' ? "1" : "0") + signature[1..]).Should().BeFalse();
    }

    [Fact(DisplayName = "BE-ORD-001 [N] Snapshot of the same order state is stable")]
    public void Ord001()
    {
        var order = NewOrder();
        OrderCancellationRules.Snapshot(order).Should().Be(OrderCancellationRules.Snapshot(order));
    }

    [Fact(DisplayName = "BE-ORD-002 [N] Fingerprint of the same order is stable")]
    public void Ord002()
    {
        var order = NewOrder();
        OrderCancellationRules.Fingerprint(order).Should().NotBeNullOrEmpty().And.Be(OrderCancellationRules.Fingerprint(order));
    }

    [Fact(DisplayName = "BE-ORD-004 [N] LinesBlocked is null when the reduction is allowed")]
    public void Ord004()
    {
        var order = NewOrder();
        OrderCancellationRules.LinesBlocked(order, [(order.Items.First(i => i.Quantity == 2).Id, 1)]).Should().BeNull();
    }

    [Fact(DisplayName = "BE-ORD-005 [N] blocked reductions return the source reason code")]
    public void Ord005()
    {
        var order = NewOrder();
        var two = order.Items.First(i => i.Quantity == 2).Id;
        OrderCancellationRules.LinesBlocked(order, [(two, 3)]).Should().Be("order.cancel_lines_invalid");
        OrderCancellationRules.LinesBlocked(order, order.Items.Select(i => (i.Id, i.Quantity)).ToArray())
            .Should().Be("order.cancel_all_lines_use_order_cancel");
    }

    private static FulfillmentSnapshot Snapshot(long version = 1) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), version, new string('A', 64), 3, 2, 1, 0, 0, 0, 0, null);

    [Fact(DisplayName = "BE-ORD-007 [N] a newer snapshot is applied")]
    public void Ord007()
    {
        var projection = new OrderFulfillmentProjection();
        var first = Snapshot();
        projection.Apply(first, Now);
        projection.Apply(first with { Version = 2, Waiting = 1, Served = 1 }, Now).Should().Be(SnapshotOutcome.Applied);
        projection.SourceVersion.Should().Be(2);
        projection.Served.Should().Be(1);
    }

    [Fact(DisplayName = "BE-ORD-008 [N] the identical snapshot reapplied is a duplicate")]
    public void Ord008()
    {
        var projection = new OrderFulfillmentProjection();
        var snapshot = Snapshot();
        projection.Apply(snapshot, Now);
        projection.Apply(snapshot, Now.AddMinutes(1)).Should().Be(SnapshotOutcome.Duplicate);
        projection.LastVerifiedAtUtc.Should().Be(Now.AddMinutes(1));
    }
}
