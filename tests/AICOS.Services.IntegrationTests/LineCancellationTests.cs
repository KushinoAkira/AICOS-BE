using System.Net;
using System.Net.Http.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.OrderCancellation;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

// HTTP TestServer + EF InMemory; Identity, Menu, JWT and service transports are explicit doubles. Not PostgreSQL/Gateway E2E.
public sealed class LineCancellationTests : IAsyncLifetime
{
    private readonly SessionBillHarness _h = new() { EnableSafeCancellation = true, EnableLineCancellation = true, DiscountActor = new DiscountActorDouble() };
    private Guid _order, _tea;
    public async Task InitializeAsync()
    {
        await _h.InitializeAsync();
        _tea = _h.AddProduct("Tea", 30000);
        _order = await _h.RoundAsync((_h.Product, 3), (_tea, 1)); // 3 x 50.000 + 1 x 30.000 = 180.000
    }
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }

    private Task<LineCancellationView?> Read(Guid? order = null) =>
        _h.OrderCashier.GetFromJsonAsync<LineCancellationView>($"/api/v1/orders/{order ?? _order}/line-cancellation");
    private Task<HttpResponseMessage> Cancel(LineCancellationView view, LineCancellationLine[] lines, string key = "line-cancel-key", string reason = "Khách đổi ý một phần", HttpClient? caller = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/orders/{view.OrderId}/line-cancellation")
        { Content = JsonContent.Create(new RequestLineCancellation(_h.Session, view.Fingerprint, lines, reason)) };
        request.Headers.Add("Idempotency-Key", key);
        return (caller ?? _h.OrderCashier).SendAsync(request);
    }
    private static Guid Line(LineCancellationView view, string name) => view.Items.Single(i => i.ProductName == name).ItemId;
    private async Task<T> Orders<T>(Func<OrderingDbContext, Task<T>> read)
    {
        using var scope = _h.Ordering.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<OrderingDbContext>());
    }
    private async Task<T> Kitchen<T>(Func<KitchenOperationsDbContext, Task<T>> read)
    {
        using var scope = _h.Kitchen.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>());
    }
    private Task<(string Name, int Quantity)[]> OrderLines() => Orders(async db =>
        (await db.Orders.Include(o => o.Items).SingleAsync(o => o.Id == _order)).Items.OrderBy(i => i.ProductName).Select(i => (i.ProductName, i.Quantity)).ToArray());
    private Task<(string Name, int Quantity)[]> TicketLines() => Kitchen(async db =>
        (await db.Tickets.Include(t => t.Items).SingleAsync(t => t.OrderId == _order)).Items.OrderBy(i => i.ProductName).Select(i => (i.ProductName, i.Quantity)).ToArray());

    [Fact]
    public async Task Reducing_part_of_a_line_keeps_the_order_and_changes_order_ticket_and_bill_together()
    {
        var view = (await Read())!;
        view.CanRequest.Should().BeTrue(); view.Items.Should().HaveCount(2);
        var response = await Cancel(view, [new(Line(view, "Bill test coffee"), 2)]); response.EnsureSuccessStatusCode();
        var op = (await response.Content.ReadFromJsonAsync<CancellationOperationView>())!;
        op.State.Should().Be("COMPLETED"); op.Scope.Should().Be("LINES");

        (await OrderLines()).Should().Equal(("Bill test coffee", 1), ("Tea", 1));
        (await TicketLines()).Should().Equal(("Bill test coffee", 1), ("Tea", 1));
        (await Orders(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == _order))).Status.Should().NotBe(OrderStatus.Cancelled);
        (await Orders(db => db.OrderItems.AsNoTracking().Where(i => i.ProductName == "Bill test coffee").Select(i => i.OriginalQuantity).SingleAsync())).Should().Be(3);
        (await Kitchen(db => db.Tickets.AsNoTracking().SingleAsync(t => t.OrderId == _order))).Status.Should().Be(AICOS.KitchenOperations.Api.Domain.Enums.KitchenTicketStatus.Pending);
        (await _h.BillAsync()).Quote.Total.Should().Be(80000); // 1 x 50.000 + 1 x 30.000
        (await Read())!.Items.Single(i => i.ProductName == "Bill test coffee").OriginalQuantity.Should().Be(3);
    }

    [Fact]
    public async Task Cancelling_a_whole_line_removes_it_while_another_line_remains()
    {
        var view = (await Read())!;
        (await Cancel(view, [new(Line(view, "Tea"), 1)])).EnsureSuccessStatusCode();
        (await OrderLines()).Should().Equal(("Bill test coffee", 3));
        (await TicketLines()).Should().Equal(("Bill test coffee", 3));
        (await _h.BillAsync()).Quote.Total.Should().Be(150000);
    }

    [Fact]
    public async Task Replay_is_idempotent_and_a_changed_payload_with_the_same_key_conflicts()
    {
        var view = (await Read())!; var coffee = Line(view, "Bill test coffee");
        (await Cancel(view, [new(coffee, 1)])).EnsureSuccessStatusCode();
        (await Cancel(view, [new(coffee, 1)])).EnsureSuccessStatusCode(); // same key and payload: same operation, no second reduction
        (await OrderLines()).Should().Equal(("Bill test coffee", 2), ("Tea", 1));
        await Cancel(view, [new(coffee, 2)]).ShouldBe(409, "order.cancel_key_conflict");
        (await Orders(db => db.Cancellations.CountAsync())).Should().Be(1);
    }

    [Fact]
    public async Task Cancelling_everything_is_refused_in_favour_of_whole_order_cancellation()
    {
        var view = (await Read())!;
        await Cancel(view, [new(Line(view, "Bill test coffee"), 3), new(Line(view, "Tea"), 1)]).ShouldBe(409, "order.cancel_all_lines_use_order_cancel");
        (await OrderLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task A_quantity_outside_the_line_is_refused(int quantity)
    {
        var view = (await Read())!;
        await Cancel(view, [new(Line(view, "Bill test coffee"), quantity)]).ShouldBe(409, "order.cancel_lines_invalid");
        await Cancel(view, [new(Guid.NewGuid(), 1)], "unknown-line-key").ShouldBe(409, "order.cancel_lines_invalid");
        await Cancel(view, [new(Line(view, "Tea"), 1), new(Line(view, "Tea"), 1)], "duplicate-line-key").ShouldBe(409, "order.cancel_lines_invalid");
        (await OrderLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
    }

    [Fact]
    public async Task Bar_already_started_rejects_without_changing_order_or_ticket()
    {
        using (var scope = _h.Kitchen.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>();
            (await db.Tickets.SingleAsync(x => x.OrderId == _order)).StartBrewing(DateTime.UtcNow); await db.SaveChangesAsync();
        }
        var view = (await Read())!;
        var response = await Cancel(view, [new(Line(view, "Tea"), 1)]); response.EnsureSuccessStatusCode();
        (await response.Content.ReadFromJsonAsync<CancellationOperationView>())!.State.Should().Be("REJECTED");
        (await OrderLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
        (await TicketLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
        (await _h.BillAsync()).Quote.Total.Should().Be(180000);
    }

    [Fact]
    public async Task A_ticket_that_disagrees_with_the_request_is_rejected_not_guessed()
    {
        using (var scope = _h.Kitchen.Services.CreateScope())
        {
            // Simulate drift: Kitchen holds a different quantity for the coffee than Ordering.
            var db = scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>();
            var ticket = await db.Tickets.Include(t => t.Items).SingleAsync(x => x.OrderId == _order);
            ticket.ReduceLines([new(Guid.NewGuid(), ticket.Items.First(i => i.ProductName == "Bill test coffee").ProductId, ticket.Items.First(i => i.ProductName == "Bill test coffee").Note, 3, 1)]);
            await db.SaveChangesAsync();
        }
        var view = (await Read())!;
        var response = await Cancel(view, [new(Line(view, "Bill test coffee"), 1)]); response.EnsureSuccessStatusCode();
        var op = (await response.Content.ReadFromJsonAsync<CancellationOperationView>())!;
        op.State.Should().Be("REJECTED"); op.ReasonCode.Should().Be("order.cancel_lines_stale");
        (await OrderLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
        // Found on real data: a stale line rejection said nothing about the Bar, so neither screen may lock the order.
        (await Read())!.CanRequest.Should().BeTrue();
        (await SafeOrderCancellationTests.Read(_h, _order))!.CanRequest.Should().BeTrue();
    }

    [Fact]
    public async Task A_rejection_because_the_bar_has_the_ticket_still_blocks_further_requests()
    {
        using (var scope = _h.Kitchen.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>();
            (await db.Tickets.SingleAsync(x => x.OrderId == _order)).StartBrewing(DateTime.UtcNow); await db.SaveChangesAsync();
        }
        var view = (await Read())!;
        (await Cancel(view, [new(Line(view, "Tea"), 1)])).EnsureSuccessStatusCode();
        var after = (await Read())!;
        after.CanRequest.Should().BeFalse(); after.ReasonCode.Should().Be("order.cancel_bar_review_required");
    }

    [Fact]
    public async Task Offline_Kitchen_leaves_it_pending_blocks_finance_and_recovers_with_the_same_operation()
    {
        _h.KitchenOffline = true;
        var view = (await Read())!;
        var response = await Cancel(view, [new(Line(view, "Tea"), 1)]);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var pending = (await response.Content.ReadFromJsonAsync<CancellationOperationView>())!;
        pending.Scope.Should().Be("LINES");
        var bill = await _h.BillAsync(); bill.Quote.OrderCancellationPending.Should().BeTrue();
        await _h.CollectAsync(bill, "cash").ShouldBe(409);
        (await Read())!.ReasonCode.Should().Be("order.cancel_pending");
        _h.KitchenOffline = false;
        var retry = await _h.OrderCashier.PostAsync($"/api/v1/orders/{_order}/cancellation/{pending.Id}/retry", null);
        retry.EnsureSuccessStatusCode();
        (await retry.Content.ReadFromJsonAsync<CancellationOperationView>())!.State.Should().Be("COMPLETED");
        (await OrderLines()).Should().Equal(("Bill test coffee", 3));
        (await _h.BillAsync()).Quote.OrderCancellationPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_fingerprint_a_paid_order_and_a_promotion_are_refused()
    {
        var view = (await Read())!; var tea = Line(view, "Tea");
        await Cancel(view with { Fingerprint = new string('A', 64) }, [new(tea, 1)]).ShouldBe(409, "order.cancel_stale");
        await Cancel(view, [new(tea, 1)], reason: " ").ShouldBe(400);
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            (await db.Orders.SingleAsync(x => x.Id == _order)).ApplyPromotion("TEST", 1000); await db.SaveChangesAsync();
        }
        var promoted = (await Read())!; promoted.ReasonCode.Should().Be("order.cancel_promotion_review_required");
        await Cancel(promoted, [new(tea, 1)], "promo-key").ShouldBe(409, "order.cancel_promotion_review_required");
    }

    [Fact]
    public async Task A_paid_session_cannot_be_reduced()
    {
        await _h.CashAsync(await _h.BillAsync());
        var view = (await Read())!; view.CanRequest.Should().BeFalse();
        await Cancel(view, [new(Line(view, "Tea"), 1)]).ShouldBe(409);
    }

    [Fact]
    public async Task Whole_order_cancellation_still_works_after_a_line_reduction()
    {
        var view = (await Read())!;
        (await Cancel(view, [new(Line(view, "Tea"), 1)])).EnsureSuccessStatusCode();
        var whole = (await SafeOrderCancellationTests.Read(_h, _order))!;
        whole.CanRequest.Should().BeTrue();
        var response = await SafeOrderCancellationTests.Cancel(_h, _order, whole, "whole-after-lines"); response.EnsureSuccessStatusCode();
        (await response.Content.ReadFromJsonAsync<CancellationOperationView>())!.Scope.Should().Be("ORDER");
        (await Orders(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == _order))).Status.Should().Be(OrderStatus.Cancelled);
        (await Kitchen(db => db.Tickets.AsNoTracking().SingleAsync(t => t.OrderId == _order))).Status.Should().Be(AICOS.KitchenOperations.Api.Domain.Enums.KitchenTicketStatus.Cancelled);
    }

    [Fact]
    public async Task Only_counter_staff_with_a_current_account_can_reduce_lines()
    {
        var view = (await Read())!;
        using var barista = _h.Ordering.As(AicosRoles.Barista, _h.Branch);
        await barista.GetAsync($"/api/v1/orders/{_order}/line-cancellation").ShouldBe(403);
        ((DiscountActorDouble)_h.DiscountActor!).Allowed = false;
        await Cancel(view, [new(Line(view, "Tea"), 1)]).ShouldBe(403);
        ((DiscountActorDouble)_h.DiscountActor!).Allowed = true;
        (await OrderLines()).Should().Equal(("Bill test coffee", 3), ("Tea", 1));
    }

    // Found on real data: the same options came back from the database in another order than the ticket holds them.
    [Theory]
    [InlineData("M, 100%, Bình thường", "M, Bình thường, 100%", true)]
    [InlineData("M, 100%, Bình thường | ít sữa", "Bình thường, 100%, M | ít sữa", true)]
    [InlineData("M, 100%, Bình thường", "M, 100%, Bình thường", true)]
    [InlineData(null, null, true)]
    [InlineData("M, 100%, Bình thường", "L, 100%, Bình thường", false)]
    [InlineData("M, 100%, Bình thường", "M, 100%", false)]
    [InlineData("M, 100%, Bình thường", null, false)]
    public void A_ticket_line_matches_whatever_order_its_options_are_listed_in(string? ticketNote, string? orderNote, bool matches)
    {
        var product = Guid.NewGuid();
        var ticket = new AICOS.KitchenOperations.Api.Domain.Entities.KitchenTicket(Guid.NewGuid(), Guid.NewGuid(), "ORD-1", Guid.NewGuid(), "A01", "DineIn", false);
        ticket.AddItem(product, "Latte", 3, ticketNote);
        var line = new AICOS.Contracts.Orders.CancelLine(Guid.NewGuid(), product, orderNote, 3, 1);
        ticket.LineMatches(line).Should().Be(matches);
        ticket.LineMatches(line with { BeforeQuantity = 2 }).Should().BeFalse(); // the quantity must agree as well
        if (matches)
        {
            ticket.ReduceLines([line]);
            ticket.Items.Single().Quantity.Should().Be(2);
        }
    }

    [Fact]
    public async Task Feature_is_off_unless_the_flag_is_enabled()
    {
        using var off = new SessionBillHarness { EnableSafeCancellation = true, DiscountActor = new DiscountActorDouble() };
        await off.InitializeAsync(); var order = await off.RoundAsync();
        (await off.OrderCashier.GetAsync($"/api/v1/orders/{order}/line-cancellation")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
