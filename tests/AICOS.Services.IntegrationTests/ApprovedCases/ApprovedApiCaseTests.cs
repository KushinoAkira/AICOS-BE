using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using static AICOS.Services.IntegrationTests.ApprovedCases.KitchenRig;
using static AICOS.Services.IntegrationTests.ApprovedCases.MenuRig;
using static AICOS.Services.IntegrationTests.ApprovedCases.OrderingRig;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

/// <summary>Approved API test cases TC-034 to TC-044, TC-049, TC-050. One method per test case ID.</summary>
public sealed class ApprovedApiCaseTests
{
    [Fact(DisplayName = "TC-034 wrong role, wrong branch and wrong brand are blocked")]
    public async Task Tc034()
    {
        using var menu = new MenuRig();
        using var ordering = new OrderingRig();
        var (_, p1) = await menu.SeedAsync();
        var before = await menu.ProductsAsync();

        await menu.Barista.Post($"{Menu}/categories", new { name = "X", sortOrder = 1 }).ShouldBe(403);
        await ordering.Cashier.Post(Orders, ordering.Body(branch: ordering.B2)).ShouldBe(403, "branch.forbidden");
        (await ordering.OrderCountAsync()).Should().Be(0);
        await menu.OtherAdmin.GetAsync($"{Menu}/products/{p1}").ShouldBe(404);
        var category = (await menu.Admin.GetFromJsonAsync<JsonElement>($"{Menu}/products/{p1}")).GetProperty("categoryId").GetGuid();
        await menu.OtherAdmin.Put($"{Menu}/products/{p1}", new { categoryId = category, name = "Hack", basePrice = 1_000 }).ShouldBe(404);
        (await menu.ProductsAsync()).Should().Be(before);
    }

    [Fact(DisplayName = "TC-035 category and product reject invalid or duplicate data")]
    public async Task Tc035()
    {
        using var menu = new MenuRig();
        var (c1, _) = await menu.SeedAsync();
        var categories = await menu.CategoriesAsync();
        var products = await menu.ProductsAsync();

        await menu.Admin.Post($"{Menu}/categories", new { name = "", sortOrder = 1 }).FieldError("Name");
        await menu.Admin.Post($"{Menu}/categories", new { name = new string('a', 101), sortOrder = 1 }).FieldError("Name");
        await menu.Admin.Post($"{Menu}/categories", new { name = "OK", sortOrder = 10_000 }).FieldError("SortOrder");
        await menu.Admin.Post($"{Menu}/categories", new { name = "C1", sortOrder = 2 }).ShouldBe(409, "category.duplicate_name");
        await menu.Admin.Post($"{Menu}/products", new { categoryId = c1, name = "P2", basePrice = 0 }).FieldError("BasePrice");
        await menu.Admin.Post($"{Menu}/products", new { categoryId = c1, name = "P2", basePrice = 100_000_001 }).FieldError("BasePrice");
        await menu.Admin.Post($"{Menu}/products", new { categoryId = Guid.NewGuid(), name = "P2", basePrice = 45_000 }).FieldError("CategoryId");
        await menu.Admin.Post($"{Menu}/products", new { categoryId = c1, name = "P1", basePrice = 45_000 }).ShouldBe(409, "product.duplicate_name");

        (await menu.CategoriesAsync()).Should().Be(categories);
        (await menu.ProductsAsync()).Should().Be(products);
    }

    [Fact(DisplayName = "TC-036 only the brand admin changes products")]
    public async Task Tc036()
    {
        using var menu = new MenuRig();
        var (c1, p1) = await menu.SeedAsync();
        var before = await menu.ProductsAsync();

        foreach (var client in new[] { menu.Manager, menu.Barista, menu.Cashier })
        {
            await client.Post($"{Menu}/products", new { categoryId = c1, name = "N", basePrice = 1_000 }).ShouldBe(403);
            await client.Put($"{Menu}/products/{p1}", new { categoryId = c1, name = "N", basePrice = 1_000 }).ShouldBe(403);
            await client.DeleteAsync($"{Menu}/products/{p1}").ShouldBe(403);
        }

        await menu.Anonymous.GetAsync($"{Menu}/products").ShouldBe(401);
        (await menu.ProductsAsync()).Should().Be(before);
    }

    [Fact(DisplayName = "TC-037 QR cart and checkout reject invalid data")]
    public async Task Tc037()
    {
        using var r = new OrderingRig();
        var table = r.Tables.Add(r.Tenant, r.B1, "T1");
        var scan = await r.Anonymous.PostOk($"{Qr}/scan", new { qrToken = table });
        var phone = r.F.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Table-Session", scan.Str("sessionToken"));

        await phone.Post($"{Qr}/cart/items", new { productId = r.Latte, quantity = 0 }).FieldError("Quantity");
        await phone.Post($"{Qr}/cart/items", new { productId = r.Latte, quantity = 100 }).FieldError("Quantity");
        await phone.Post($"{Qr}/cart/items", new { productId = r.Latte, quantity = 1, note = new string('a', 301) }).FieldError("Note");
        await phone.Post($"{Qr}/cart/items", new { productId = Guid.NewGuid(), quantity = 1 }).ShouldBe(422, "qr.item_unavailable");
        await phone.Post($"{Qr}/checkout", new { note = (string?)null }).ShouldBe(422, "qr.cart_empty");
        (await r.OrderCountAsync()).Should().Be(0);
    }

    [Fact(DisplayName = "TC-038 invalid QR code and table session are refused")]
    public async Task Tc038()
    {
        using var r = new OrderingRig();
        var closed = r.Tables.Add(r.Tenant, r.B1, "T3", canOrder: false);

        await r.Anonymous.Post($"{Qr}/scan", new { qrToken = "unknown-code" }).ShouldBe(404);
        await r.Anonymous.Post($"{Qr}/scan", new { qrToken = closed }).ShouldBe(422, "qr.ordering_closed");
        await r.Anonymous.GetAsync($"{Qr}/cart").ShouldBe(401, "qr.session_invalid");
        var forged = r.F.CreateClient();
        forged.DefaultRequestHeaders.Add("X-Table-Session", "made-up-session");
        await forged.GetAsync($"{Qr}/cart").ShouldBe(401, "qr.session_invalid");
        (await r.Cashier.GetFromJsonAsync<JsonElement>($"{Qr}/sessions")).GetArrayLength().Should().Be(0);
    }

    [Fact(DisplayName = "TC-040 only counter staff of the branch create orders")]
    public async Task Tc040()
    {
        using var r = new OrderingRig();

        await r.Anonymous.Post(Orders, r.Body()).ShouldBe(401);
        await r.Barista.Post(Orders, r.Body()).ShouldBe(403);
        await r.Cashier.Post(Orders, r.Body(branch: r.B2)).ShouldBe(403, "branch.forbidden");
        (await r.OrderCountAsync()).Should().Be(0);
    }

    [Fact(DisplayName = "TC-042 only the owning customer places and reads a takeaway order")]
    public async Task Tc042()
    {
        using var r = new OrderingRig();
        var body = new { branchId = r.B1, slotStartUtc = OrderingRig.Slot(11), items = new[] { new { productId = r.Latte, quantity = 1 } } };

        await r.Anonymous.Post($"{Orders}/pickup", body).ShouldBe(401);
        await r.Cashier.Post($"{Orders}/pickup", body).ShouldBe(403);
        var mine = await r.PickupAsync();
        var before = (await r.GetAsync(mine.Id())).ToString();
        await r.OtherCustomer.GetAsync($"{Orders}/{mine.Id()}").ShouldBe(404);
        (await r.GetAsync(mine.Id())).ToString().Should().Be(before);
    }

    [Fact(DisplayName = "TC-043 preparation status update rejects invalid input")]
    public async Task Tc043()
    {
        using var k = new KitchenRig();
        var eligible = await k.NewTicketAsync("E-1");
        var unpaid = await k.NewTicketAsync("U-1", "Takeaway");

        await k.SetAsync(eligible, "Pending").FieldError("status");
        await k.Barista.Put($"{Kitchen}/tickets/{eligible}/status", new { status = "Brewing", expectedStatus = "Pending" }).FieldError("expectedStatus");
        await k.SetAsync(unpaid, "Brewing").ShouldBe(422, "ticket.not_paid");
        await k.SetAsync(Guid.NewGuid(), "Brewing").ShouldBe(404);
        (await k.StatusAsync(eligible)).Should().Be("Pending");
        (await k.StatusAsync(unpaid)).Should().Be("Pending");
    }

    [Fact(DisplayName = "TC-044 only the bar team of the branch changes preparation status")]
    public async Task Tc044()
    {
        using var k = new KitchenRig();
        var id = await k.NewTicketAsync("E-1");

        await k.SetAsync(id, "Brewing", k.Anonymous).ShouldBe(401);
        await k.SetAsync(id, "Brewing", k.Cashier).ShouldBe(403);
        await k.SetAsync(id, "Brewing", k.F.As(AicosRoles.Barista, k.B2)).ShouldBe(403, "branch.forbidden");
        (await k.StatusAsync(id)).Should().Be("Pending");
    }

    [Fact(DisplayName = "TC-049 cancel is refused outside the allowed conditions")]
    public async Task Tc049()
    {
        using var r = new OrderingRig();
        var open = await r.NewOrderAsync();
        var paid = await r.NewOrderAsync();
        await r.F.HandleAsync(r.Paid(paid));
        var voided = await r.NewOrderAsync();
        await r.Cashier.PostOk($"{Orders}/{voided.Id()}/cancel", new { reason = "x" });
        var started = await r.PickupAsync();
        await r.F.HandleAsync(r.Paid(started));
        await r.F.HandleAsync(new KitchenOrderStartedIntegrationEvent(r.Tenant, Guid.NewGuid(), started.Id(), r.B1, DateTime.UtcNow));

        await r.Cashier.Post($"{Orders}/{open.Id()}/cancel", new { reason = new string('a', 301) }).FieldError("Reason");
        await r.Cashier.Post($"{Orders}/{paid.Id()}/cancel", new { reason = "x" }).ShouldBe(422, "order.paid");
        await r.Cashier.Post($"{Orders}/{voided.Id()}/cancel", new { reason = "x" }).ShouldBe(409, "order.already_cancelled");
        await r.Customer.Post($"{Orders}/{started.Id()}/cancel", new { }).ShouldBe(422, "order.cannot_cancel_now");

        (await r.StatusAsync(open.Id())).Should().Be("Pending");
        (await r.StatusAsync(paid.Id())).Should().Be("Confirmed");
        (await r.StatusAsync(voided.Id())).Should().Be("Cancelled");
        (await r.StatusAsync(started.Id())).Should().Be("Preparing");
    }

    [Fact(DisplayName = "TC-050 only the owner or counter staff cancel an order")]
    public async Task Tc050()
    {
        using var r = new OrderingRig();
        var mine = await r.PickupAsync();

        await r.Anonymous.Post($"{Orders}/{mine.Id()}/cancel", new { }).ShouldBe(401);
        await r.OtherCustomer.Post($"{Orders}/{mine.Id()}/cancel", new { }).ShouldBe(404);
        await r.Barista.Post($"{Orders}/{mine.Id()}/cancel", new { }).ShouldBe(403);
        (await r.StatusAsync(mine.Id())).Should().Be("Pending");
    }
}
