using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Features.Qr;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AICOS.Services.IntegrationTests;

/// <summary>
/// Gate C of the guest ordering plan: replay-safe checkout (Idempotency-Key), cart version, order lookup by key, absolute cart upsert and the
/// capabilities document. HTTP contract tests on EF InMemory with fake service clients, so they prove behaviour and contracts, not PostgreSQL
/// concurrency. Phones that send no key must behave exactly as before (covered by <see cref="QrOrderTests"/>, which stays untouched).
/// </summary>
public sealed class QrIdempotentCheckoutTests : IDisposable
{
    private const string Qr = "/api/v1/orders/qr";
    private const string SessionHeader = "X-Table-Session";
    private const string KeyHeader = "Idempotency-Key";
    private const string Key = "checkout-0001-aaaa";

    private readonly FakeMenu _menu = new();
    private readonly FakeTableQr _tables = new();
    private readonly ServiceFactory<OrderingService, OrderingDbContext> _f;
    private readonly Guid _tenant = ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId;
    private readonly Guid _branch;
    private readonly Guid _latte;
    private readonly Guid _cake;

    public QrIdempotentCheckoutTests()
    {
        _f = new ServiceFactory<OrderingService, OrderingDbContext>(services =>
        {
            services.RemoveAll<IMenuCatalogClient>();
            services.AddSingleton<IMenuCatalogClient>(_menu);
            services.RemoveAll<ITableQrClient>();
            services.AddSingleton<ITableQrClient>(_tables);
            services.RemoveAll<IVoucherClient>();
            services.AddSingleton<IVoucherClient>(new FakeVouchers());
        });
        _branch = _f.Branches.Add(_tenant, name: "Quận 1");
        _latte = _menu.Add(_branch, "Latte", 55_000);
        _cake = _menu.Add(_branch, "Bánh", 30_000);
    }

    public void Dispose() => _f.Dispose();

    private async Task<(HttpClient Phone, Guid SessionId)> PhoneAtAsync(string tableCode)
    {
        var qr = _tables.Add(_tenant, _branch, tableCode);
        using var anonymous = _f.CreateClient();
        var scan = await anonymous.PostOk($"{Qr}/scan", new { qrToken = qr });
        var phone = _f.CreateClient();
        phone.DefaultRequestHeaders.Add(SessionHeader, scan.GetProperty("sessionToken").GetString());
        return (phone, scan.GetProperty("sessionId").GetGuid());
    }

    /// <summary>The cart of this phone: every guest phone at a table has its own.</summary>
    private Guid CartOf(HttpClient phone, Guid sessionId)
    {
        var tokens = _f.Services.GetRequiredService<GuestSessionTokens>();
        tokens.TryRead(phone.DefaultRequestHeaders.GetValues(SessionHeader).Single(), out _, out var guest).Should().BeTrue();
        return QrCartStore.CartId(sessionId, null, guest);
    }

    private static Task<HttpResponseMessage> CheckoutAsync(HttpClient phone, string? key, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Qr}/checkout") { Content = JsonContent.Create(body ?? new { note = (string?)null }) };
        if (key is not null) request.Headers.Add(KeyHeader, key);
        return phone.SendAsync(request);
    }

    private static Task<JsonElement> CartAsync(HttpClient phone) => phone.GetFromJsonAsync<JsonElement>($"{Qr}/cart")!;

    private static async Task AddAsync(HttpClient phone, Guid product, int quantity = 1) =>
        (await phone.Post($"{Qr}/cart/items", new { productId = product, quantity })).EnsureSuccessStatusCode();

    private async Task<int> OrderCountAsync()
    {
        using var scope = _f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().Orders.CountAsync();
    }

    [Fact]
    public async Task Capabilities_tell_the_phone_what_exists_and_that_bill_later_does_not()
    {
        using var anonymous = _f.CreateClient();
        var caps = await anonymous.GetFromJsonAsync<JsonElement>($"{Qr}/capabilities");
        caps.GetProperty("idempotentCheckout").GetBoolean().Should().BeTrue();
        caps.GetProperty("cartVersion").GetBoolean().Should().BeTrue();
        caps.GetProperty("orderByKey").GetBoolean().Should().BeTrue();
        caps.GetProperty("cartUpsert").GetBoolean().Should().BeTrue();
        caps.GetProperty("guestBillLater").GetBoolean().Should().BeFalse("orders from the table QR are still paid before the bar makes them");
    }

    [Fact]
    public async Task Without_a_key_checkout_behaves_as_before()
    {
        var (phone, _) = await PhoneAtAsync("K1");
        await AddAsync(phone, _cake);
        var first = await CheckoutAsync(phone, null);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Headers.Contains("Idempotent-Replay").Should().BeFalse();
        await CheckoutAsync(phone, null).ShouldBe(422, "qr.cart_empty");
        (await OrderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_same_key_returns_the_same_order_and_never_a_second_one()
    {
        var (phone, _) = await PhoneAtAsync("K2");
        await AddAsync(phone, _cake, 2);
        var first = await CheckoutAsync(phone, Key);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var order = await first.Body();

        var again = await CheckoutAsync(phone, Key);
        again.StatusCode.Should().Be(HttpStatusCode.OK, "a replay is not a new creation");
        again.Headers.GetValues("Idempotent-Replay").Should().ContainSingle("true");
        (await again.Body()).Id().Should().Be(order.Id());
        (await OrderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_replay_leaves_a_cart_filled_in_the_meantime_untouched()
    {
        var (phone, _) = await PhoneAtAsync("K3");
        await AddAsync(phone, _cake);
        var order = await (await CheckoutAsync(phone, Key)).Body();

        await AddAsync(phone, _latte, 3);   // another round is being prepared
        var replay = await CheckoutAsync(phone, Key);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replay.Body()).Id().Should().Be(order.Id());
        var cart = await CartAsync(phone);
        cart.GetProperty("itemCount").GetInt32().Should().Be(3, "the replay did not consume the new cart");
        (await OrderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_new_key_for_a_new_round_makes_a_new_order()
    {
        var (phone, _) = await PhoneAtAsync("K4");
        await AddAsync(phone, _cake);
        var first = await (await CheckoutAsync(phone, Key)).Body();
        await AddAsync(phone, _latte);
        var second = await CheckoutAsync(phone, "checkout-0002-bbbb");
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        (await second.Body()).Id().Should().NotBe(first.Id());
        (await OrderCountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task The_same_key_with_a_different_note_is_refused_not_answered_with_the_old_order()
    {
        var (phone, _) = await PhoneAtAsync("K5");
        await AddAsync(phone, _cake);
        (await CheckoutAsync(phone, Key, new { note = "no sugar" })).StatusCode.Should().Be(HttpStatusCode.Created);
        await CheckoutAsync(phone, Key, new { note = "extra sugar" }).ShouldBe(409, "qr.request_key_conflict");
        (await CheckoutAsync(phone, Key, new { note = "  no sugar " })).StatusCode.Should().Be(HttpStatusCode.OK, "only trimming differs");
        (await OrderCountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123456789012345678901")]
    public async Task A_key_outside_8_to_80_characters_is_refused_before_anything_is_taken(string key)
    {
        var (phone, _) = await PhoneAtAsync("K6");
        await AddAsync(phone, _cake);
        await CheckoutAsync(phone, key).ShouldBe(400, "validation_failed");
        (await CartAsync(phone)).GetProperty("itemCount").GetInt32().Should().Be(1, "the cart was not taken");
        (await OrderCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_same_key_at_two_tables_is_two_different_requests()
    {
        var (one, _) = await PhoneAtAsync("K7A");
        var (two, _) = await PhoneAtAsync("K7B");
        await AddAsync(one, _cake);
        await AddAsync(two, _cake);
        var a = await (await CheckoutAsync(one, Key)).Body();
        var bResponse = await CheckoutAsync(two, Key);
        bResponse.StatusCode.Should().Be(HttpStatusCode.Created, "a key is scoped to its table session");
        (await bResponse.Body()).Id().Should().NotBe(a.Id());
    }

    [Fact]
    public async Task A_cart_that_changed_since_it_was_reviewed_is_put_back_and_nothing_is_ordered()
    {
        var (phone, _) = await PhoneAtAsync("K8");
        await AddAsync(phone, _cake);
        var reviewed = (await CartAsync(phone)).GetProperty("version").GetString();
        reviewed.Should().NotBeNullOrEmpty();
        await AddAsync(phone, _latte, 2);   // the other phone of the table adds something

        await CheckoutAsync(phone, Key, new { note = (string?)null, cartVersion = reviewed }).ShouldBe(409, "qr.cart_changed");
        var cart = await CartAsync(phone);
        cart.GetProperty("itemCount").GetInt32().Should().Be(3, "both phones' items are still in the cart");
        (await OrderCountAsync()).Should().Be(0);

        var current = cart.GetProperty("version").GetString();
        current.Should().NotBe(reviewed);
        (await CheckoutAsync(phone, Key, new { note = (string?)null, cartVersion = current })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task The_cart_version_depends_on_content_only()
    {
        var (phone, _) = await PhoneAtAsync("K9");
        await AddAsync(phone, _cake);
        await AddAsync(phone, _latte);
        var before = (await CartAsync(phone)).GetProperty("version").GetString();
        var latteLine = (await CartAsync(phone)).GetProperty("lines").EnumerateArray().First(l => l.GetProperty("productId").GetGuid() == _latte).GetProperty("lineId").GetGuid();
        (await phone.Put($"{Qr}/cart/items/{latteLine}", new { quantity = 4 })).EnsureSuccessStatusCode();
        var changed = (await CartAsync(phone)).GetProperty("version").GetString();
        changed.Should().NotBe(before);
        (await phone.Put($"{Qr}/cart/items/{latteLine}", new { quantity = 1 })).EnsureSuccessStatusCode();
        (await CartAsync(phone)).GetProperty("version").GetString().Should().Be(before, "same lines and quantities, same version");
    }

    [Fact]
    public async Task What_became_of_a_checkout_can_be_asked_by_its_key()
    {
        var (phone, _) = await PhoneAtAsync("K10");
        await phone.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(404, "qr.operation_not_found");
        await phone.GetAsync($"{Qr}/orders/by-key/short").ShouldBe(400, "validation_failed");

        await AddAsync(phone, _cake);
        var order = await (await CheckoutAsync(phone, Key)).Body();
        var found = await phone.GetAsync($"{Qr}/orders/by-key/{Key}");
        found.StatusCode.Should().Be(HttpStatusCode.OK);
        (await found.Body()).Id().Should().Be(order.Id());

        var (other, _) = await PhoneAtAsync("K10B");
        await other.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(404, "qr.operation_not_found");   // another table cannot see it
        using var noToken = _f.CreateClient();
        await noToken.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(401, "qr.session_invalid");
    }

    [Fact]
    public async Task A_process_that_died_after_taking_the_cart_loses_nothing_when_the_phone_retries()
    {
        var (phone, sessionId) = await PhoneAtAsync("K11");
        await AddAsync(phone, _cake, 2);
        await AddAsync(phone, _latte);

        // What a checkout does first, then the process dies: the cart is empty, the lines are only in the pending record.
        using (var scope = _f.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<QrCartStore>();
            var cart = CartOf(phone, sessionId);
            var lines = await store.TakeAsync(_tenant, cart, default);
            lines.Should().HaveCount(2);
            await store.SavePendingAsync(_tenant, cart, QrCheckoutIdempotency.StoredKey(sessionId, Key), lines, default);
        }

        (await CartAsync(phone)).GetProperty("itemCount").GetInt32().Should().Be(0);
        await phone.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(409, "qr.operation_pending");

        var retry = await CheckoutAsync(phone, Key);
        retry.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await retry.Body();
        body.GetProperty("items").GetArrayLength().Should().Be(2);
        body.GetProperty("items").EnumerateArray().Sum(i => i.GetProperty("quantity").GetInt32()).Should().Be(3);
        (await OrderCountAsync()).Should().Be(1);
        (await phone.GetAsync($"{Qr}/orders/by-key/{Key}")).StatusCode.Should().Be(HttpStatusCode.OK, "the pending record is gone, the order is there");
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("[]")]
    [InlineData("[{\"lineId\":\"00000000-0000-0000-0000-000000000001\",\"quantity\":0}]")]
    [InlineData("[{\"ProductId\":\"00000000-0000-0000-0000-000000000000\",\"Quantity\":2,\"OptionIds\":null}]")]
    public async Task A_damaged_pending_record_is_ignored_and_the_checkout_goes_on_from_the_cart(string damaged)
    {
        var (phone, sessionId) = await PhoneAtAsync("K15");
        await AddAsync(phone, _cake, 2);
        using (var scope = _f.Services.CreateScope())
        {
            var hashes = scope.ServiceProvider.GetRequiredService<AICOS.BuildingBlocks.Caching.IHashStore>();
            var stored = QrCheckoutIdempotency.StoredKey(sessionId, Key);
            await hashes.SetFieldAsync($"t:{_tenant:N}:qrpending:{CartOf(phone, sessionId):N}:{stored}", "lines", damaged, TimeSpan.FromMinutes(5));
        }

        await phone.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(404, "qr.operation_not_found");   // a damaged record is not "pending"
        var response = await CheckoutAsync(phone, Key);
        response.StatusCode.Should().Be(HttpStatusCode.Created, "never a 500 because of a damaged record");
        (await response.Body()).GetProperty("items").EnumerateArray().Sum(i => i.GetProperty("quantity").GetInt32()).Should().Be(2);
        (await OrderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_checkout_that_fails_puts_the_cart_back_and_forgets_the_pending_record()
    {
        var (phone, sessionId) = await PhoneAtAsync("K12");
        await AddAsync(phone, _cake);
        _menu.SoldOut(_branch, _cake);   // sold out between adding and ordering
        await CheckoutAsync(phone, Key).ShouldBe(422, "qr.cart_has_problems");
        (await CartAsync(phone)).GetProperty("itemCount").GetInt32().Should().Be(1, "nothing was lost");
        (await OrderCountAsync()).Should().Be(0);
        await phone.GetAsync($"{Qr}/orders/by-key/{Key}").ShouldBe(404, "qr.operation_not_found");
        sessionId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Upsert_sets_an_absolute_quantity_so_a_repeated_request_changes_nothing()
    {
        var (phone, _) = await PhoneAtAsync("K13");
        for (var i = 0; i < 3; i++)
        {
            var cart = await phone.Put($"{Qr}/cart/items", new { productId = _latte, quantity = 2, note = "less ice" });
            cart.EnsureSuccessStatusCode();
        }

        var view = await CartAsync(phone);
        view.GetProperty("lines").GetArrayLength().Should().Be(1);
        view.GetProperty("itemCount").GetInt32().Should().Be(2, "repeating an upsert is harmless, unlike adding");

        // Adding is still additive, for the phones that use it.
        await AddAsync(phone, _cake);
        await AddAsync(phone, _cake);
        (await CartAsync(phone)).GetProperty("itemCount").GetInt32().Should().Be(4);

        (await phone.Put($"{Qr}/cart/items", new { productId = _latte, quantity = 0, note = "less ice" })).EnsureSuccessStatusCode();
        (await CartAsync(phone)).GetProperty("lines").GetArrayLength().Should().Be(1, "quantity 0 removes the line");
    }

    [Fact]
    public async Task Upsert_refuses_bad_input_and_unavailable_items()
    {
        var (phone, _) = await PhoneAtAsync("K14");
        await phone.Put($"{Qr}/cart/items", new { productId = _latte, quantity = 100 }).ShouldBe(400, "validation_failed");
        await phone.Put($"{Qr}/cart/items", new { productId = Guid.Empty, quantity = 1 }).ShouldBe(400, "validation_failed");
        await phone.Put($"{Qr}/cart/items", new { productId = Guid.NewGuid(), quantity = 1 }).ShouldBe(422, "qr.item_unavailable");
        using var noToken = _f.CreateClient();
        await noToken.Put($"{Qr}/cart/items", new { productId = _latte, quantity = 1 }).ShouldBe(401, "qr.session_invalid");
    }
}
