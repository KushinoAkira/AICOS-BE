using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

// HTTP TestServer + EF InMemory; Identity, Payments and Kitchen are in-process doubles. Not PostgreSQL/Gateway E2E.
public sealed class TableMergeTests : IAsyncLifetime
{
    private readonly DiscountActorDouble _actor = new();
    private readonly SessionBillHarness _h = new() { EnableTableMerge = true, EnableTableTransfer = true, EnableSeatingLink = true, EnableSessionDiscount = true, EnableAdmissionCapture = true };
    private Guid _target;       // the harness session (A01): the table that stays
    private Guid _targetTable;

    public async Task InitializeAsync()
    {
        _h.DiscountActor = _actor;
        await _h.InitializeAsync();
        _target = _h.Session; _targetTable = _h.Table;
    }
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }

    private record Other(Guid SessionId, Guid TableId, string Qr);

    /// <summary>A second open table with one unpaid round of one product; Kitchen holds its ticket.</summary>
    private async Task<Other> OtherTableAsync(string code, int rounds = 1)
    {
        var qr = _h.AddTransferTarget(code);
        using var guest = _h.Ordering.CreateClient();
        var scan = await (await guest.PostAsJsonAsync("/api/v1/orders/qr/scan", new { qrToken = qr })).Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = scan.GetProperty("sessionId").GetGuid();
        var tableId = await Db(db => db.TableSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.TableId).SingleAsync());
        for (var i = 0; i < rounds; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders")
            {
                Content = JsonContent.Create(new
                {
                    type = "DineIn", branchId = _h.Branch, tableId, tableNumber = code, tableQrToken = qr, expectedSessionId = sessionId,
                    items = new[] { new { productId = _h.Product, quantity = 1 } }
                })
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            var response = await _h.OrderCashier.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            await _h.Kitchen.HandleAsync(_h.Ordering.Events.Published.OfType<OrderCreatedIntegrationEvent>().Last(e => e.OrderId == id));
        }
        return new(sessionId, tableId, qr);
    }

    private static string Url(Guid id) => $"/api/v1/orders/qr/sessions/{id}/merge";
    private Task<HttpResponseMessage> Merge(Guid into, Other from, string key = "merge-key-one", HttpClient? caller = null, Guid? expectedTarget = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(into))
        { Content = JsonContent.Create(new MergeTablesRequest(from.SessionId, from.TableId, expectedTarget ?? _targetTable)) };
        request.Headers.Add("Idempotency-Key", key);
        return (caller ?? _h.OrderCashier).SendAsync(request);
    }
    private async Task<T> Db<T>(Func<OrderingDbContext, Task<T>> read)
    {
        using var scope = _h.Ordering.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<OrderingDbContext>());
    }

    [Fact]
    public async Task Merging_moves_every_order_closes_the_source_and_makes_one_bill_for_all_of_it()
    {
        await _h.RoundAsync();
        var other = await OtherTableAsync("B01", rounds: 2);
        var response = await Merge(_target, other);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = (await response.Content.ReadFromJsonAsync<MergeTablesResponse>())!;
        body.Orders.Should().Be(2); body.TableCode.Should().Be("A01"); body.SourceTableCode.Should().Be("B01"); body.SyncStatus.Should().Be("COMPLETED");

        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == _target))).Should().Be(3);
        (await Db(db => db.Orders.AsNoTracking().Where(o => o.TableSessionId == _target).AllAsync(o => o.TableNumber == "A01" && o.TableId == _targetTable))).Should().BeTrue();
        var source = await Db(db => db.TableSessions.AsNoTracking().SingleAsync(s => s.Id == other.SessionId));
        source.Status.Should().Be(TableSessionStatus.Closed);
        (await Db(db => db.TableSessions.AsNoTracking().SingleAsync(s => s.Id == _target))).IsOpen.Should().BeTrue();
        // one bill: the three rounds of 50.000 are collected together
        (await _h.BillAsync()).Quote.Total.Should().Be(150000);
        // Kitchen shows every drink at the staying table
        using var scope = _h.Kitchen.Services.CreateScope();
        var tickets = await scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>().Tickets.ToListAsync();
        tickets.Should().HaveCount(3); tickets.Should().OnlyContain(t => t.TableNumber == "A01");
    }

    [Fact]
    public async Task A_Kitchen_outage_leaves_the_merge_done_and_pending_then_the_retry_relabels_the_tickets()
    {
        var other = await OtherTableAsync("B01");
        _h.KitchenOffline = true;
        var response = await Merge(_target, other);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var pending = await response.Content.ReadFromJsonAsync<MergeTablesResponse>();
        pending!.SyncStatus.Should().Be("PENDING_SYNC");
        (await Db(db => db.Orders.AsNoTracking().AllAsync(o => o.TableSessionId == _target))).Should().BeTrue();

        // while the label is pending nothing else may move either table
        await Merge(_target, other, "merge-key-two").ShouldBe(409);

        _h.KitchenOffline = false;
        using (var scope = _h.Ordering.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<TableTransferDispatcher>().TryAsync(pending.OperationId, default)).Should().BeTrue();
        using (var scope = _h.Kitchen.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>().Tickets.SingleAsync()).TableNumber.Should().Be("A01");
        (await Merge(_target, other)).StatusCode.Should().Be(HttpStatusCode.OK); // replay of the same key: nothing new, now complete
    }

    [Fact]
    public async Task The_same_key_replays_and_a_different_request_under_that_key_is_refused()
    {
        var other = await OtherTableAsync("B01"); var third = await OtherTableAsync("C01");
        var first = (await (await Merge(_target, other)).Content.ReadFromJsonAsync<MergeTablesResponse>())!;
        var again = (await (await Merge(_target, other)).Content.ReadFromJsonAsync<MergeTablesResponse>())!;
        again.OperationId.Should().Be(first.OperationId);
        (await Db(db => db.TableTransfers.CountAsync())).Should().Be(1);
        await Merge(_target, third).ShouldBe(409, "table.merge_key_conflict");
    }

    [Fact]
    public async Task A_merged_session_can_still_be_transferred_and_its_tickets_follow()
    {
        await _h.RoundAsync();
        var other = await OtherTableAsync("B01");
        (await Merge(_target, other)).StatusCode.Should().Be(HttpStatusCode.OK);
        var qr = _h.AddTransferTarget("D01");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/orders/qr/sessions/{_target}/transfer")
        { Content = JsonContent.Create(new { expectedTableId = _targetTable, targetQrToken = qr }) };
        request.Headers.Add("Idempotency-Key", "move-after-merge");
        (await _h.OrderCashier.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = _h.Kitchen.Services.CreateScope();
        var tickets = await scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>().Tickets.ToListAsync();
        tickets.Should().HaveCount(2); tickets.Should().OnlyContain(t => t.TableNumber == "D01");
        var history = await _h.OrderCashier.GetFromJsonAsync<JsonElement>($"/api/v1/orders/qr/sessions/{_target}/transfers");
        history.GetArrayLength().Should().Be(2);
        history.EnumerateArray().Select(x => x.GetProperty("kind").GetString()).Should().BeEquivalentTo(["MERGE", "TRANSFER"]);
    }

    [Fact]
    public async Task Check_lists_reasons_without_changing_anything()
    {
        var other = await OtherTableAsync("B01", rounds: 2);
        var ok = (await _h.OrderCashier.GetFromJsonAsync<MergeCheckView>($"{Url(_target)}?sourceSessionId={other.SessionId}"))!;
        ok.Eligible.Should().BeTrue(); ok.SourceOrders.Should().Be(2); ok.SourceAmount.Should().Be(100000);
        await _h.RoundAsync(); await _h.CashAsync(await _h.BillAsync()); // the staying table is collected
        var blocked = (await _h.OrderCashier.GetFromJsonAsync<MergeCheckView>($"{Url(_target)}?sourceSessionId={other.SessionId}"))!;
        blocked.Eligible.Should().BeFalse(); blocked.Reasons.Should().Contain("billing.session_frozen");
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == other.SessionId))).Should().Be(2);
    }

    [Fact]
    public async Task A_frozen_or_paid_bill_on_either_side_blocks_the_merge()
    {
        await _h.RoundAsync();
        var other = await OtherTableAsync("B01");
        var bill = await _h.BillAsync();
        await _h.CashAsync(bill);
        await Merge(_target, other).ShouldBe(409, "billing.session_frozen");   // paid
        // and the paid table cannot be poured into another one either
        var third = await OtherTableAsync("C01");
        var request = new HttpRequestMessage(HttpMethod.Post, Url(third.SessionId))
        { Content = JsonContent.Create(new MergeTablesRequest(_target, _targetTable, third.TableId)) };
        request.Headers.Add("Idempotency-Key", "merge-key-three");
        await _h.OrderCashier.SendAsync(request).ShouldBe(409, "billing.session_frozen");
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == other.SessionId))).Should().Be(1);
    }

    [Fact]
    public async Task A_manual_discount_on_the_source_must_be_removed_first()
    {
        await _h.RoundAsync(); await _h.RoundAsync();
        var path = $"/api/v1/orders/qr/sessions/{_target}/manual-discount";
        var view = (await _h.OrderCashier.GetFromJsonAsync<SessionDiscountView>(path))!;
        (await SessionDiscountTests.Set(_h.OrderCashier, _target, view, 10000)).EnsureSuccessStatusCode();
        var staying = await OtherTableAsync("B01");
        // the discounted table is the source this time
        var request = new HttpRequestMessage(HttpMethod.Post, Url(staying.SessionId))
        { Content = JsonContent.Create(new MergeTablesRequest(_target, _targetTable, staying.TableId)) };
        request.Headers.Add("Idempotency-Key", "merge-key-one");
        await _h.OrderCashier.SendAsync(request).ShouldBe(409, "merge.source_discount");
        // the other direction is allowed: the staying table's discount is flagged for review by the bill, not lost silently
        (await Merge(_target, staying)).StatusCode.Should().Be(HttpStatusCode.OK);
        var merged = (await _h.OrderCashier.GetFromJsonAsync<SessionDiscountView>(path))!;
        merged.ReviewRequired.Should().BeTrue(); merged.Subtotal.Should().Be(150000); merged.Discount.Should().Be(10000); merged.Total.Should().Be(140000);
    }

    [Fact]
    public async Task Stale_tables_the_same_table_and_a_closed_session_are_refused()
    {
        var other = await OtherTableAsync("B01");
        await Merge(_target, other, "merge-key-one", expectedTarget: Guid.NewGuid()).ShouldBe(409, "table.merge_stale");
        var self = new Other(_target, _targetTable, "");
        await Merge(_target, self, "merge-key-two").ShouldBe(400);
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            (await db.TableSessions.SingleAsync(s => s.Id == other.SessionId)).Close(TableSessionCloseReason.Staff, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        await Merge(_target, other, "merge-key-three").ShouldBe(409, "qr.session_closed");
    }

    [Fact]
    public async Task A_session_in_another_branch_and_a_missing_key_are_refused()
    {
        var foreign = new TableSession(_h.Tenant, Guid.NewGuid(), Guid.NewGuid(), "X01", DateTime.UtcNow);
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            db.TableSessions.Add(foreign);
            await db.SaveChangesAsync();
        }
        await Merge(_target, new Other(foreign.Id, foreign.TableId, "")).ShouldBe(403);
        var other = await OtherTableAsync("B01");
        await Merge(_target, other, key: "short").ShouldBe(400);
    }

    [Fact]
    public async Task The_merged_table_leaves_its_seating_group_and_a_pair_dissolves()
    {
        var other = await OtherTableAsync("B01");
        (await _h.OrderCashier.PostAsJsonAsync($"/api/v1/orders/qr/sessions/{_target}/seating-link", new SeatingLinkRequest(other.SessionId))).EnsureSuccessStatusCode();
        (await Merge(_target, other)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Db(db => db.TableSessions.AsNoTracking().AllAsync(s => s.SeatingGroupId == null))).Should().BeTrue();
    }

    [Fact]
    public async Task Only_current_counter_staff_can_merge_and_the_flag_gates_the_endpoint()
    {
        var other = await OtherTableAsync("B01");
        using var barista = _h.Ordering.As(AicosRoles.Barista, _h.Branch);
        await Merge(_target, other, "merge-key-one", barista).ShouldBe(403);
        _actor.Allowed = false;
        await Merge(_target, other, "merge-key-two").ShouldBe(403, "discount.actor_changed");
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == other.SessionId))).Should().Be(1);

        using var off = new SessionBillHarness { EnableTableTransfer = true };
        await off.InitializeAsync();
        var response = await off.OrderCashier.PostAsJsonAsync(Url(off.Session), new MergeTablesRequest(Guid.NewGuid(), Guid.NewGuid(), off.Table));
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // ---- moving chosen orders to another table ----

    private static string MoveUrl(Guid id) => $"/api/v1/orders/qr/sessions/{id}/move-orders";
    private Task<HttpResponseMessage> Move(Guid[] orders, Guid? toSession = null, Guid? toTable = null, string? toQr = null, string key = "move-key-one", HttpClient? caller = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, MoveUrl(_target))
        { Content = JsonContent.Create(new MoveOrdersRequest(orders, _targetTable, toSession, toTable, toQr)) };
        request.Headers.Add("Idempotency-Key", key);
        return (caller ?? _h.OrderCashier).SendAsync(request);
    }

    [Fact]
    public async Task Moving_one_round_to_an_open_table_splits_the_bills_and_relabels_only_that_ticket()
    {
        var keep = await _h.RoundAsync(); var go = await _h.RoundAsync();
        var other = await OtherTableAsync("B01");
        var response = await Move([go], other.SessionId, other.TableId);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = (await response.Content.ReadFromJsonAsync<MoveOrdersResponse>())!;
        body.Orders.Should().Be(1); body.OpenedTarget.Should().BeFalse(); body.TableCode.Should().Be("B01"); body.SourceTableCode.Should().Be("A01");

        (await Db(db => db.Orders.AsNoTracking().Where(o => o.Id == go).Select(o => new { o.TableSessionId, o.TableNumber }).SingleAsync()))
            .Should().Be(new { TableSessionId = (Guid?)other.SessionId, TableNumber = (string?)"B01" });
        (await Db(db => db.Orders.AsNoTracking().Where(o => o.Id == keep).Select(o => o.TableSessionId).SingleAsync())).Should().Be(_target);
        (await _h.BillAsync()).Quote.Total.Should().Be(50000);   // the staying table keeps one round
        (await Db(db => db.TableSessions.AsNoTracking().AllAsync(s => s.Status == TableSessionStatus.Open))).Should().BeTrue();
        using var scope = _h.Kitchen.Services.CreateScope();
        var tickets = (await scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>().Tickets.ToListAsync()).ToDictionary(t => t.OrderId);
        tickets[go].TableNumber.Should().Be("B01"); tickets[keep].TableNumber.Should().Be("A01");
        var history = await _h.OrderCashier.GetFromJsonAsync<JsonElement>($"/api/v1/orders/qr/sessions/{other.SessionId}/transfers");
        history[0].GetProperty("kind").GetString().Should().Be("MOVE_ORDERS");
        history[0].GetProperty("sourceSessionId").GetGuid().Should().Be(_target);
    }

    [Fact]
    public async Task Moving_to_a_free_table_opens_a_session_there()
    {
        await _h.RoundAsync(); var go = await _h.RoundAsync();
        var qr = _h.AddTransferTarget("D01");
        var response = await Move([go], toQr: qr);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = (await response.Content.ReadFromJsonAsync<MoveOrdersResponse>())!;
        body.OpenedTarget.Should().BeTrue(); body.TableCode.Should().Be("D01");
        var session = await Db(db => db.TableSessions.AsNoTracking().SingleAsync(s => s.Id == body.TargetSessionId));
        session.IsOpen.Should().BeTrue(); session.TableCode.Should().Be("D01");
        (await Db(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == go))).TableSessionId.Should().Be(body.TargetSessionId);
        // the same key replays the same answer and opens nothing more
        var again = (await (await Move([go], toQr: qr)).Content.ReadFromJsonAsync<MoveOrdersResponse>())!;
        again.OperationId.Should().Be(body.OperationId); again.TargetSessionId.Should().Be(body.TargetSessionId);
        (await Db(db => db.TableSessions.AsNoTracking().CountAsync())).Should().Be(2);
    }

    [Fact]
    public async Task Moving_needs_something_left_and_only_this_tables_unpaid_orders()
    {
        var only = await _h.RoundAsync();
        var other = await OtherTableAsync("B01");
        var theirs = await Db(db => db.Orders.AsNoTracking().Where(o => o.TableSessionId == other.SessionId).Select(o => o.Id).SingleAsync());
        await Move([only], other.SessionId, other.TableId).ShouldBe(409, "move.all_orders");
        var second = await _h.RoundAsync();
        await Move([second, theirs], other.SessionId, other.TableId, key: "move-key-two").ShouldBe(409, "move.order_not_found");
        await Move([second], other.SessionId, Guid.NewGuid(), key: "move-key-three").ShouldBe(409, "table.merge_stale");
        await Move([second], other.SessionId, other.TableId, key: "move-key-four", caller: _h.Ordering.As(AicosRoles.Barista, _h.Branch)).ShouldBe(403);
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == _target))).Should().Be(2);
    }

    [Fact]
    public async Task A_collected_table_a_taken_table_a_discount_and_bad_requests_are_refused()
    {
        await _h.RoundAsync(); var go = await _h.RoundAsync();
        var other = await OtherTableAsync("B01"); var qr = _h.AddTransferTarget("D01");
        await Move([go], toQr: _h.Qr).ShouldBe(409, "merge.same_table");       // the table the orders are on
        await Move([go], other.SessionId, other.TableId, qr, key: "move-key-two").ShouldBe(400);   // two targets
        await Move([], toQr: qr, key: "move-key-three").ShouldBe(400);                  // no orders
        await Move([go], toQr: qr, key: "short").ShouldBe(400);                         // bad key
        var path = $"/api/v1/orders/qr/sessions/{_target}/manual-discount";
        var view = (await _h.OrderCashier.GetFromJsonAsync<SessionDiscountView>(path))!;
        (await SessionDiscountTests.Set(_h.OrderCashier, _target, view, 10000)).EnsureSuccessStatusCode();
        await Move([go], toQr: qr, key: "move-key-four").ShouldBe(409, "merge.source_discount");
        (await SessionDiscountTests.Set(_h.OrderCashier, _target, (await _h.OrderCashier.GetFromJsonAsync<SessionDiscountView>(path))!, 0)).EnsureSuccessStatusCode();
        await _h.CashAsync(await _h.BillAsync());
        await Move([go], toQr: qr, key: "move-key-five").ShouldBe(409, "billing.session_frozen");
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == _target))).Should().Be(2);
    }

    [Fact]
    public async Task A_free_table_with_guests_already_is_refused_and_an_outage_leaves_the_move_pending()
    {
        await _h.RoundAsync(); var go = await _h.RoundAsync();
        var other = await OtherTableAsync("B01");
        await Move([go], toQr: other.Qr).ShouldBe(409, "table.target_occupied");
        _h.KitchenOffline = true;
        var response = await Move([go], other.SessionId, other.TableId, key: "move-key-two");
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await Move([go], other.SessionId, other.TableId, key: "move-key-three").ShouldBe(409);
    }

    private record ItemMove(Guid SourceSessionId, string SourceTableCode, Guid TargetSessionId, Guid TableId, string TableCode, int Units, int Orders,
        bool OpenedTarget, Guid OperationId, string SyncStatus);

    private Task<HttpResponseMessage> MoveItems((Guid ItemId, int Quantity)[] lines, Guid? toSession = null, Guid? toTable = null, string? toQr = null, string key = "item-key-one")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/orders/qr/sessions/{_target}/move-items")
        { Content = JsonContent.Create(new MoveItemsRequest([.. lines.Select(l => new MoveItemLine(l.ItemId, l.Quantity))], _targetTable, toSession, toTable, toQr)) };
        request.Headers.Add("Idempotency-Key", key);
        return _h.OrderCashier.SendAsync(request);
    }

    private Task<Guid> ItemOf(Guid order) => Db(db => db.Orders.AsNoTracking().Where(o => o.Id == order).SelectMany(o => o.Items).Select(i => i.Id).SingleAsync());

    [Fact]
    public async Task Moving_served_items_makes_a_new_served_order_at_the_other_table_with_its_own_bill()
    {
        var round = await _h.RoundAsync((_h.Product, 3));       // 150000, one line of three cups
        await _h.ServeAsync(round);
        var other = await OtherTableAsync("B01");
        var item = await ItemOf(round);
        var response = await MoveItems([(item, 1)], other.SessionId, other.TableId);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());   // the new ticket is not at the Kitchen yet
        var body = (await response.Content.ReadFromJsonAsync<ItemMove>())!;
        body.Units.Should().Be(1); body.Orders.Should().Be(1); body.TableCode.Should().Be("B01"); body.SourceTableCode.Should().Be("A01");

        var source = await Db(db => db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.Id == round));
        source.Items.Single().Quantity.Should().Be(2); source.Items.Single().OriginalQuantity.Should().BeNull(); source.FinalAmount.Should().Be(100000);
        var copy = await Db(db => db.Orders.AsNoTracking().Include(o => o.Items).SingleAsync(o => o.TableSessionId == other.SessionId && o.Id != round && o.DeliveredAtUtc != null));
        copy.Items.Single().Quantity.Should().Be(1); copy.FinalAmount.Should().Be(50000); copy.TableNumber.Should().Be("B01");
        copy.Status.Should().Be(source.Status); copy.DeliveredAtUtc.Should().Be(source.DeliveredAtUtc); copy.PaymentStatus.Should().Be(source.PaymentStatus);
        (await _h.BillAsync()).Quote.Total.Should().Be(100000);      // money is conserved: 150000 = 100000 here + 50000 there
        // the Kitchen ticket of the new order comes from the admission outbox and is marked delivered, so nothing is brewed again
        var row = await Db(db => db.AdmissionOutbox.AsNoTracking().SingleAsync(x => x.OrderId == copy.Id));
        AICOS.Ordering.Api.Features.KitchenAdmission.AdmissionProjection.Request(row, copy).Source.DeliveredAtUtc.Should().NotBeNull();

        var history = await _h.OrderCashier.GetFromJsonAsync<JsonElement>($"/api/v1/orders/qr/sessions/{other.SessionId}/transfers");
        history[0].GetProperty("kind").GetString().Should().Be("MOVE_ITEMS");
        // the same key answers the same and makes nothing more; another body under it conflicts
        var again = (await (await MoveItems([(item, 1)], other.SessionId, other.TableId)).Content.ReadFromJsonAsync<ItemMove>())!;
        again.OperationId.Should().Be(body.OperationId);
        (await Db(db => db.Orders.AsNoTracking().CountAsync(o => o.TableSessionId == other.SessionId))).Should().Be(2);
        await MoveItems([(item, 2)], other.SessionId, other.TableId).ShouldBe(409, "table.move_key_conflict");
    }

    [Fact]
    public async Task Moving_every_unit_of_a_served_order_moves_that_order_and_a_free_table_gets_a_session()
    {
        var stay = await _h.RoundAsync(); var go = await _h.RoundAsync((_h.Product, 2));
        await _h.ServeAsync(stay); await _h.ServeAsync(go);
        var qr = _h.AddTransferTarget("D01");
        var response = await MoveItems([(await ItemOf(go), 2)], toQr: qr);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted);
        var body = (await response.Content.ReadFromJsonAsync<ItemMove>())!;
        body.OpenedTarget.Should().BeTrue(); body.Units.Should().Be(2);
        var moved = await Db(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == go));      // the same order, not a copy
        moved.TableSessionId.Should().Be(body.TargetSessionId); moved.TableNumber.Should().Be("D01");
        (await Db(db => db.Orders.AsNoTracking().CountAsync())).Should().Be(2);
        (await _h.BillAsync()).Quote.Total.Should().Be(50000);
    }

    [Fact]
    public async Task Items_that_are_not_served_or_would_leave_nothing_or_do_not_exist_are_refused()
    {
        var fresh = await _h.RoundAsync((_h.Product, 2));
        var other = await OtherTableAsync("B01");
        await MoveItems([(await ItemOf(fresh), 1)], other.SessionId, other.TableId).ShouldBe(409, "split.not_served");
        await _h.ServeAsync(fresh);
        await MoveItems([(await ItemOf(fresh), 2)], other.SessionId, other.TableId, key: "item-key-two").ShouldBe(409, "move.all_orders");
        await MoveItems([(Guid.NewGuid(), 1)], other.SessionId, other.TableId, key: "item-key-three").ShouldBe(409, "move.item_not_found");
        await MoveItems([(await ItemOf(fresh), 3)], other.SessionId, other.TableId, key: "item-key-four").ShouldBe(409, "move.item_not_found");
        await MoveItems([], other.SessionId, other.TableId, key: "item-key-five").ShouldBe(400);
        await MoveItems([(await ItemOf(fresh), 1)], other.SessionId, other.TableId, key: "short").ShouldBe(400);
        (await Db(db => db.Orders.AsNoTracking().CountAsync())).Should().Be(2);
    }

    [Fact]
    public async Task Items_are_refused_once_the_bill_is_collected()
    {
        var round = await _h.RoundAsync((_h.Product, 2));
        await _h.ServeAsync(round);
        var other = await OtherTableAsync("B01");
        await _h.CashAsync(await _h.BillAsync());
        var response = await MoveItems([(await ItemOf(round), 1)], other.SessionId, other.TableId);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Db(db => db.Orders.AsNoTracking().CountAsync())).Should().Be(2);
    }
}
