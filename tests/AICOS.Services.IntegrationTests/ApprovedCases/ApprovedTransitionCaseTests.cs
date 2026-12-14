using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using static AICOS.Services.IntegrationTests.ApprovedCases.KitchenRig;
using static AICOS.Services.IntegrationTests.ApprovedCases.OrderingRig;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

/// <summary>Approved state transition test cases TC-077 to TC-084. One method per test case ID.</summary>
public sealed class ApprovedTransitionCaseTests
{
    private static KitchenOrderStartedIntegrationEvent Started(OrderingRig r, Guid order) => new(r.Tenant, Guid.NewGuid(), order, r.B1, DateTime.UtcNow);

    private static KitchenOrderReadyIntegrationEvent Ready(OrderingRig r, Guid order) => new(r.Tenant, Guid.NewGuid(), order, "X", r.B1, "T1", DateTime.UtcNow);

    private static T Last<T>(RecordingEventBus bus) => bus.Published.OfType<T>().Last();

    [Fact(DisplayName = "TC-077 order Pending to Confirmed on successful payment")]
    public async Task Tc077()
    {
        using var r = new OrderingRig();
        var order = await r.NewOrderAsync();
        var paid = r.Paid(order);

        await r.F.HandleAsync(paid);
        var first = await r.GetAsync(order.Id());
        (first.Str("status"), first.Str("paymentStatus")).Should().Be(("Confirmed", "Paid"));
        await r.F.HandleAsync(paid);
        (await r.GetAsync(order.Id())).ToString().Should().Be(first.ToString());

        var voided = await r.NewOrderAsync();
        await r.Cashier.PostOk($"{Orders}/{voided.Id()}/cancel", new { reason = "x" });
        await r.F.HandleAsync(r.Paid(voided));
        var late = await r.GetAsync(voided.Id());
        (late.Str("status"), late.Str("refundStatus")).Should().Be(("Cancelled", "Needed"));
    }

    [Fact(DisplayName = "TC-078 order to Preparing when the bar starts")]
    public async Task Tc078()
    {
        using var r = new OrderingRig();
        using var k = new KitchenRig(r.B1);
        var order = await r.NewOrderAsync("DineIn");
        await r.F.HandleAsync(r.Paid(order));
        await k.F.HandleAsync(Last<OrderCreatedIntegrationEvent>(r.F.Events));
        var ticket = k.TicketId(order.Str("orderCode"));

        await k.SetAsync(ticket, "Brewing", k.Cashier).ShouldBe(403);
        await k.SetAsync(ticket, "Brewing").ShouldBe(200);
        var started = Last<KitchenOrderStartedIntegrationEvent>(k.F.Events);
        await r.F.HandleAsync(started);

        (await k.StatusAsync(ticket)).Should().Be("Brewing");
        (await r.StatusAsync(order.Id())).Should().Be("Preparing");
        k.Notifier.Statuses.Should().Contain(s => s.Status == "Brewing");
        await r.F.HandleAsync(started);
        (await r.StatusAsync(order.Id())).Should().Be("Preparing");
        await k.Barista.Put($"{Kitchen}/tickets/{ticket}/status", new { status = "ReadyForPickup", expectedStatus = "Pending", expectedRemakeCount = 0 }).ShouldBe(409, "ticket.stale");
        await r.F.HandleAsync(Ready(r, order.Id()));
        await r.F.HandleAsync(started);
        (await r.StatusAsync(order.Id())).Should().Be("Ready");
    }

    [Fact(DisplayName = "TC-079 order to Ready when the bar finishes")]
    public async Task Tc079()
    {
        using var r = new OrderingRig();
        using var k = new KitchenRig(r.B1);
        var order = await r.NewOrderAsync("DineIn");
        await r.F.HandleAsync(r.Paid(order));
        await k.F.HandleAsync(Last<OrderCreatedIntegrationEvent>(r.F.Events));
        var ticket = k.TicketId(order.Str("orderCode"));
        await k.SetAsync(ticket, "Brewing").ShouldBe(200);
        await r.F.HandleAsync(Last<KitchenOrderStartedIntegrationEvent>(k.F.Events));

        await k.SetAsync(ticket, "ReadyForPickup", k.Cashier).ShouldBe(403);
        await k.SetAsync(ticket, "ReadyForPickup").ShouldBe(200);
        var ready = Last<KitchenOrderReadyIntegrationEvent>(k.F.Events);
        await r.F.HandleAsync(ready);

        var read = await r.GetAsync(order.Id());
        read.Str("status").Should().Be("Ready");
        read.GetProperty("readyAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        k.Notifier.Ready.Should().Contain(n => n.OrderCode == order.Str("orderCode"));
        await r.F.HandleAsync(ready);
        (await r.GetAsync(order.Id())).Str("readyAtUtc").Should().Be(read.Str("readyAtUtc"));

        await r.F.HandleAsync(new KitchenOrderRemakeIntegrationEvent(r.Tenant, Guid.NewGuid(), order.Id(), r.B1, "spill", 1, DateTime.UtcNow));
        (await r.StatusAsync(order.Id())).Should().Be("Preparing");
        await r.F.HandleAsync(Ready(r, order.Id()));
        (await r.StatusAsync(order.Id())).Should().Be("Ready");

        var voided = await r.NewOrderAsync();
        await r.Cashier.PostOk($"{Orders}/{voided.Id()}/cancel", new { reason = "x" });
        await r.F.HandleAsync(Ready(r, voided.Id()));
        (await r.StatusAsync(voided.Id())).Should().Be("Cancelled");
    }

    [Fact(DisplayName = "TC-080 order Ready to Completed on hand-over")]
    public async Task Tc080()
    {
        using var r = new OrderingRig();
        var paid = await r.NewOrderAsync("DineIn");
        await r.F.HandleAsync(r.Paid(paid));
        await r.F.HandleAsync(Ready(r, paid.Id()));
        await r.Barista.Post($"{Orders}/{paid.Id()}/deliver", new { }).ShouldBe(403);
        var delivered = await r.Cashier.PostOk($"{Orders}/{paid.Id()}/deliver", new { });
        delivered.Str("status").Should().Be("Completed");
        delivered.GetProperty("deliveredAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        Last<OrderDeliveredIntegrationEvent>(r.F.Events).DeliveredBy.Should().Be(r.CashierId);

        var preparing = await r.NewOrderAsync("DineIn");
        await r.F.HandleAsync(Started(r, preparing.Id()));
        await r.Cashier.Post($"{Orders}/{preparing.Id()}/deliver", new { }).ShouldBe(422, "order.not_ready");

        var unpaid = await r.NewOrderAsync("DineIn");
        await r.F.HandleAsync(Ready(r, unpaid.Id()));
        (await r.Cashier.PostOk($"{Orders}/{unpaid.Id()}/deliver", new { })).Str("status").Should().Be("Ready");
        await r.F.HandleAsync(r.Paid(unpaid));
        (await r.StatusAsync(unpaid.Id())).Should().Be("Completed");

        var voided = await r.NewOrderAsync("DineIn");
        await r.Cashier.PostOk($"{Orders}/{voided.Id()}/cancel", new { reason = "x" });
        await r.Cashier.Post($"{Orders}/{voided.Id()}/deliver", new { }).ShouldBe(422, "order.cancelled");
    }

    [Fact(DisplayName = "TC-081 order to Cancelled by counter and by manager exception")]
    public async Task Tc081()
    {
        using var r = new OrderingRig();
        var unpaid = await r.NewOrderAsync();
        var paid = await r.NewOrderAsync();
        await r.F.HandleAsync(r.Paid(paid));

        (await r.Cashier.PostOk($"{Orders}/{unpaid.Id()}/cancel", new { reason = "left" })).Str("status").Should().Be("Cancelled");
        await r.Cashier.Post($"{Orders}/{paid.Id()}/cancel", new { reason = "x" }).ShouldBe(422, "order.paid");
        await r.Cashier.Post($"{Orders}/{paid.Id()}/exception", new { reason = "x" }).ShouldBe(403);
        await r.Manager.PostOk($"{Orders}/{paid.Id()}/exception", new { reason = "spilled", refundKind = "Cancellation" });

        (await r.StatusAsync(paid.Id())).Should().Be("Cancelled");
        r.Payments.Refunds.Should().ContainSingle();
        await r.Cashier.Post($"{Orders}/{unpaid.Id()}/cancel", new { reason = "x" }).ShouldBe(409, "order.already_cancelled");
    }

    [Fact(DisplayName = "TC-082 kitchen ticket Pending to Brewing")]
    public async Task Tc082()
    {
        using var k = new KitchenRig();
        var id = await k.NewTicketAsync("E-1");

        await k.SetAsync(id, "Brewing", k.Cashier).ShouldBe(403);
        await k.SetAsync(id, "Brewing").ShouldBe(200);
        var read = await k.GetAsync(id);
        read.Str("status").Should().Be("Brewing");
        read.GetProperty("brewingStartedAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        k.F.Events.Published.OfType<KitchenOrderStartedIntegrationEvent>().Should().ContainSingle();
        await k.SetAsync(id, "Brewing").ShouldBe(422, "ticket.not_pending");
        await k.Barista.Put($"{Kitchen}/tickets/{id}/status", new { status = "Brewing", expectedStatus = "Pending", expectedRemakeCount = 0 }).ShouldBe(200);
        await k.Barista.Put($"{Kitchen}/tickets/{id}/status", new { status = "Brewing", expectedStatus = "Pending", expectedRemakeCount = 5 }).ShouldBe(409, "ticket.stale");
        k.F.Events.Published.OfType<KitchenOrderStartedIntegrationEvent>().Should().ContainSingle();
    }

    [Fact(DisplayName = "TC-083 kitchen ticket to ReadyForPickup")]
    public async Task Tc083()
    {
        using var k = new KitchenRig();
        var id = await k.NewTicketAsync("E-1");
        await k.SetAsync(id, "Brewing").ShouldBe(200);

        await k.SetAsync(id, "ReadyForPickup", k.Cashier).ShouldBe(403);
        await k.SetAsync(id, "ReadyForPickup").ShouldBe(200);
        var read = await k.GetAsync(id);
        read.Str("status").Should().Be("ReadyForPickup");
        read.GetProperty("readyAtUtc").ValueKind.Should().Be(JsonValueKind.String);
        k.Notifier.Ready.Should().ContainSingle();

        var done = await k.NewTicketAsync("E-2");
        await k.SetAsync(done, "ReadyForPickup").ShouldBe(200);
        await k.SetAsync(done, "Completed").ShouldBe(200);
        await k.SetAsync(done, "ReadyForPickup").ShouldBe(422, "ticket.not_brewing");
        (await k.StatusAsync(done)).Should().Be("Completed");
    }

    [Fact(DisplayName = "TC-084 kitchen ticket ReadyForPickup to Completed")]
    public async Task Tc084()
    {
        using var k = new KitchenRig();
        var ready = await k.NewTicketAsync("E-1");
        await k.SetAsync(ready, "ReadyForPickup").ShouldBe(200);
        var pending = await k.NewTicketAsync("E-2");

        await k.SetAsync(ready, "Completed", k.Cashier).ShouldBe(403);
        await k.SetAsync(ready, "Completed").ShouldBe(200);
        (await k.StatusAsync(ready)).Should().Be("Completed");
        await k.SetAsync(pending, "Completed").ShouldBe(422, "ticket.not_ready");
        (await k.StatusAsync(pending)).Should().Be("Pending");
        var queue = await k.Barista.GetFromJsonAsync<JsonElement>($"{Kitchen}/queue");
        queue.EnumerateArray().Select(t => t.Str("orderCode")).Should().NotContain("E-1");
    }
}
