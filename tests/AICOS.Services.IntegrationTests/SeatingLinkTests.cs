using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Ordering.Api.Persistence;
using AICOS.Payments.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AICOS.Services.IntegrationTests;

// HTTP TestServer + EF InMemory; Identity is an explicit double. Not PostgreSQL/Gateway E2E.
public sealed class SeatingLinkTests : IAsyncLifetime
{
    private readonly DiscountActorDouble _actor = new();
    private readonly SessionBillHarness _h = new() { EnableSeatingLink = true };
    private Guid _a, _b, _c;
    public async Task InitializeAsync()
    {
        _h.DiscountActor = _actor;
        await _h.InitializeAsync();
        _a = _h.Session; _b = await OpenSessionAsync("B01"); _c = await OpenSessionAsync("C01");
    }
    public Task DisposeAsync() { _h.Dispose(); return Task.CompletedTask; }

    private async Task<Guid> OpenSessionAsync(string code)
    {
        var qr = _h.AddTransferTarget(code);
        using var guest = _h.Ordering.CreateClient();
        var scan = await (await guest.PostAsJsonAsync("/api/v1/orders/qr/scan", new { qrToken = qr })).Content.ReadFromJsonAsync<JsonElement>();
        return scan.GetProperty("sessionId").GetGuid();
    }
    private static string Url(Guid id) => $"/api/v1/orders/qr/sessions/{id}/seating-link";
    private Task<HttpResponseMessage> Link(Guid from, Guid to, HttpClient? caller = null) => (caller ?? _h.OrderCashier).PostAsJsonAsync(Url(from), new SeatingLinkRequest(to));
    private Task<SeatingLinkView?> View(Guid id) => _h.OrderCashier.GetFromJsonAsync<SeatingLinkView>(Url(id));
    private async Task<T> Db<T>(Func<OrderingDbContext, Task<T>> read)
    {
        using var scope = _h.Ordering.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<OrderingDbContext>());
    }

    [Fact]
    public async Task Linking_two_open_tables_groups_them_and_both_sides_see_the_group()
    {
        var view = (await (await Link(_a, _b)).Content.ReadFromJsonAsync<SeatingLinkView>())!;
        view.GroupId.Should().NotBeNull(); view.Members.Select(m => m.TableCode).Should().BeEquivalentTo(["A01", "B01"]);
        var other = (await View(_b))!; other.GroupId.Should().Be(view.GroupId); other.Members.Should().HaveCount(2);
        (await View(_c))!.GroupId.Should().BeNull();
    }

    [Fact]
    public async Task Linking_changes_no_order_bill_or_session_state()
    {
        var order = await _h.RoundAsync();
        var before = await Db(db => db.Orders.AsNoTracking().Where(o => o.Id == order).Select(o => new { o.Status, o.TableSessionId, o.PaymentStatus }).SingleAsync());
        (await Link(_a, _b)).StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await Db(db => db.Orders.AsNoTracking().Where(o => o.Id == order).Select(o => new { o.Status, o.TableSessionId, o.PaymentStatus }).SingleAsync());
        after.Should().Be(before);
        (await Db(db => db.TableSessions.AsNoTracking().Where(s => s.Id == _a || s.Id == _b).AllAsync(s => s.Status == TableSessionStatus.Open))).Should().BeTrue();
        using var payments = _h.Payments.Services.CreateScope();
        (await payments.ServiceProvider.GetRequiredService<PaymentsDbContext>().SessionBills.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Linking_is_idempotent_and_a_third_table_joins_the_existing_group()
    {
        var first = (await (await Link(_a, _b)).Content.ReadFromJsonAsync<SeatingLinkView>())!;
        var again = (await (await Link(_b, _a)).Content.ReadFromJsonAsync<SeatingLinkView>())!;
        again.GroupId.Should().Be(first.GroupId);
        var third = (await (await Link(_c, _a)).Content.ReadFromJsonAsync<SeatingLinkView>())!;
        third.GroupId.Should().Be(first.GroupId); third.Members.Should().HaveCount(3);
    }

    [Fact]
    public async Task Two_different_groups_are_not_merged_silently()
    {
        var d = await OpenSessionAsync("D01"); await Link(_a, _b); await Link(_c, d);
        await Link(_a, _c).ShouldBe(409, "seating.already_linked");
    }

    [Fact]
    public async Task A_group_holds_at_most_six_tables()
    {
        var ids = new List<Guid> { _a, _b, _c };
        foreach (var code in new[] { "D01", "E01", "F01", "G01" }) ids.Add(await OpenSessionAsync(code));
        foreach (var id in ids.Skip(1).Take(5)) (await Link(_a, id)).StatusCode.Should().Be(HttpStatusCode.OK);
        await Link(_a, ids[6]).ShouldBe(409, "seating.group_full");
    }

    [Fact]
    public async Task Unlinking_a_table_leaves_the_others_and_a_pair_dissolves()
    {
        await Link(_a, _b); await Link(_a, _c);
        (await _h.OrderCashier.DeleteAsync(Url(_c))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await View(_a))!.Members.Should().HaveCount(2);
        (await _h.OrderCashier.DeleteAsync(Url(_b))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await View(_a))!.GroupId.Should().BeNull();
        (await Db(db => db.TableSessions.AsNoTracking().AllAsync(s => s.SeatingGroupId == null))).Should().BeTrue();
        (await _h.OrderCashier.DeleteAsync(Url(_c))).StatusCode.Should().Be(HttpStatusCode.OK); // unlinked already: no-op
    }

    [Fact]
    public async Task A_closed_session_drops_out_of_the_group_and_cannot_be_linked()
    {
        await Link(_a, _b); await Link(_a, _c);
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            (await db.TableSessions.SingleAsync(s => s.Id == _c)).Close(TableSessionCloseReason.Staff, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        (await View(_a))!.Members.Select(m => m.TableCode).Should().BeEquivalentTo(["A01", "B01"]);
        (await View(_c))!.GroupId.Should().BeNull();
        var d = await OpenSessionAsync("D01");
        await Link(d, _c).ShouldBe(409, "seating.session_closed");
    }

    [Fact]
    public async Task Different_branch_same_table_and_self_are_refused()
    {
        await Link(_a, _a).ShouldBe(400);
        var other = new TableSession(_h.Tenant, Guid.NewGuid(), Guid.NewGuid(), "X01", DateTime.UtcNow);
        using (var scope = _h.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            db.TableSessions.Add(other);
            await db.SaveChangesAsync();
        }
        await Link(_a, other.Id).ShouldBe(403); // the cashier has no access to the other branch
    }

    [Fact]
    public async Task Only_counter_staff_with_a_current_account_can_change_links()
    {
        using var barista = _h.Ordering.As(AicosRoles.Barista, _h.Branch);
        await Link(_a, _b, barista).ShouldBe(403);
        _actor.Allowed = false;
        await Link(_a, _b).ShouldBe(403, "discount.actor_changed");
        (await _h.OrderCashier.GetAsync(Url(_a))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _actor.Allowed = true;
        (await View(_a))!.GroupId.Should().BeNull(); // the refused call changed nothing
    }

    [Fact]
    public async Task Feature_is_off_unless_the_flag_is_enabled()
    {
        using var off = new SessionBillHarness { DiscountActor = new DiscountActorDouble() };
        await off.InitializeAsync();
        (await off.OrderCashier.GetAsync(Url(off.Session))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
