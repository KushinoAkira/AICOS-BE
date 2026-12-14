using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Events;
using AICOS.KitchenOperations.Api;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.KitchenOperations.Api.Services;
using AICOS.MenuCatalog.Api;
using AICOS.MenuCatalog.Api.Persistence;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AICOS.Services.IntegrationTests.ApprovedCases;

internal static class Expect
{
    public static async Task FieldError(this Task<HttpResponseMessage> request, string field)
    {
        var response = await request;
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        JsonDocument.Parse(text).RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name)
            .Should().Contain(n => n.StartsWith(field, StringComparison.OrdinalIgnoreCase), text);
    }

    public static string Str(this JsonElement element, string name) => element.GetProperty(name).GetString()!;
}

internal sealed class OrderingRig : IDisposable
{
    public const string Orders = "/api/v1/orders";
    public const string Qr = "/api/v1/orders/qr";
    public static readonly DateTimeOffset Now = new(2026, 10, 26, 3, 0, 0, TimeSpan.Zero);

    public readonly FakeMenu Menu = new();
    public readonly FakeVouchers Vouchers = new();
    public readonly FakePayments Payments = new();
    public readonly FakeTableQr Tables = new();
    public readonly ServiceFactory<OrderingService, OrderingDbContext> F;
    public readonly Guid Tenant = ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId;
    public readonly Guid B1, B2, Latte;
    public readonly Guid CashierId = Guid.NewGuid();
    public readonly Guid CustomerId = Guid.NewGuid();
    public readonly HttpClient Cashier, Manager, Barista, Customer, OtherCustomer, Anonymous;

    public OrderingRig()
    {
        F = new ServiceFactory<OrderingService, OrderingDbContext>(services =>
        {
            services.RemoveAll<IMenuCatalogClient>();
            services.AddSingleton<IMenuCatalogClient>(Menu);
            services.RemoveAll<IVoucherClient>();
            services.AddSingleton<IVoucherClient>(Vouchers);
            services.RemoveAll<IPaymentClient>();
            services.AddSingleton<IPaymentClient>(Payments);
            services.RemoveAll<ITableQrClient>();
            services.AddSingleton<ITableQrClient>(Tables);
        });
        F.Clock.Now = Now;
        B1 = F.Branches.Add(Tenant, name: "B1");
        B2 = F.Branches.Add(Tenant, name: "B2");
        Latte = Menu.Add(B1, "Latte", 45_000);
        Cashier = F.As(AicosRoles.Cashier, B1, CashierId);
        Manager = F.As(AicosRoles.BranchManager, B1);
        Barista = F.As(AicosRoles.Barista, B1);
        Customer = F.As(AicosRoles.Customer, userId: CustomerId);
        OtherCustomer = F.As(AicosRoles.Customer, userId: Guid.NewGuid());
        Anonymous = F.CreateClient();
    }

    public object Body(string type = "Takeaway", Guid? branch = null) =>
        new { branchId = branch, type, items = new[] { new { productId = Latte, quantity = 1 } } };

    public Task<JsonElement> NewOrderAsync(string type = "Takeaway") => Cashier.PostOk(Orders, Body(type));

    public static DateTime Slot(int localHour) => new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc).AddHours(localHour - 7);

    public async Task<JsonElement> PickupAsync(int localHour = 11) => await Customer.PostOk($"{Orders}/pickup",
        new { branchId = B1, slotStartUtc = Slot(localHour), items = new[] { new { productId = Latte, quantity = 1 } } });

    public Task<JsonElement> GetAsync(Guid id) => Manager.GetFromJsonAsync<JsonElement>($"{Orders}/{id}");

    public async Task<string> StatusAsync(Guid id) => (await GetAsync(id)).Str("status");

    public async Task<int> OrderCountAsync() => (await Manager.GetFromJsonAsync<JsonElement>(Orders)).GetArrayLength();

    public PaymentSucceededEvent Paid(JsonElement order) => new(
        Tenant, B1, Guid.NewGuid(), order.Id(), order.GetProperty("finalAmount").GetDecimal(), "Mock", F.Clock.Now.UtcDateTime);

    public void Dispose() => F.Dispose();
}

internal sealed class KitchenRig : IDisposable
{
    public const string Kitchen = "/api/v1/kitchen";

    public readonly RecordingNotifier Notifier = new();
    public readonly ServiceFactory<KitchenOperationsService, KitchenOperationsDbContext> F;
    public readonly Guid Tenant = ServiceFactory<KitchenOperationsService, KitchenOperationsDbContext>.DefaultTenantId;
    public readonly Guid B1, B2;
    public readonly HttpClient Barista, Cashier, Anonymous;

    public KitchenRig(Guid? b1 = null)
    {
        F = new ServiceFactory<KitchenOperationsService, KitchenOperationsDbContext>(services =>
        {
            services.RemoveAll<IKitchenNotifier>();
            services.AddSingleton<IKitchenNotifier>(Notifier);
        });
        B1 = F.Branches.Add(Tenant, name: "B1", id: b1);
        B2 = F.Branches.Add(Tenant, name: "B2");
        Barista = F.As(AicosRoles.Barista, B1);
        Cashier = F.As(AicosRoles.Cashier, B1);
        Anonymous = F.CreateClient();
    }

    public OrderCreatedIntegrationEvent Created(string code, string type = "DineIn") => new(
        Tenant, Guid.NewGuid(), code, B1, null, null, null, type == "DineIn" ? "T1" : null, type, 45_000, false, null,
        [new OrderItemDto(Guid.NewGuid(), "Latte", 45_000, 1, null)], DateTime.UtcNow);

    public Guid TicketId(string code)
    {
        using var scope = F.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>();
        return db.Tickets.AsEnumerable().Single(t => t.OrderCode == code).Id;
    }

    public async Task<Guid> NewTicketAsync(string code, string type = "DineIn")
    {
        await F.HandleAsync(Created(code, type));
        return TicketId(code);
    }

    public Task<HttpResponseMessage> SetAsync(Guid id, string status, HttpClient? client = null) =>
        (client ?? Barista).Put($"{Kitchen}/tickets/{id}/status", new { status });

    public Task<JsonElement> GetAsync(Guid id) => Barista.GetFromJsonAsync<JsonElement>($"{Kitchen}/tickets/{id}");

    public async Task<string> StatusAsync(Guid id) => (await GetAsync(id)).Str("status");

    public void Dispose() => F.Dispose();
}

internal sealed class MenuRig : IDisposable
{
    public const string Menu = "/api/v1/menu";

    public readonly ServiceFactory<MenuCatalogService, MenuCatalogDbContext> F = new();
    public readonly Guid B1;
    public readonly Guid OtherTenant = Guid.NewGuid();
    public readonly HttpClient Admin, OtherAdmin, Manager, Barista, Cashier, Anonymous;

    public MenuRig()
    {
        var tenant = ServiceFactory<MenuCatalogService, MenuCatalogDbContext>.DefaultTenantId;
        B1 = F.Branches.Add(tenant, name: "B1");
        F.Branches.Add(OtherTenant, name: "Other");
        Admin = F.As(AicosRoles.BrandAdmin);
        OtherAdmin = F.As(AicosRoles.BrandAdmin, tenantId: OtherTenant);
        Manager = F.As(AicosRoles.BranchManager, B1);
        Barista = F.As(AicosRoles.Barista, B1);
        Cashier = F.As(AicosRoles.Cashier, B1);
        Anonymous = F.CreateClient();
    }

    public async Task<(Guid Category, Guid Product)> SeedAsync()
    {
        var category = await Admin.PostOk($"{Menu}/categories", new { name = "C1", sortOrder = 1 });
        var product = await Admin.PostOk($"{Menu}/products", new { categoryId = category.Id(), name = "P1", basePrice = 45_000 });
        return (category.Id(), product.Id());
    }

    public async Task<string> ProductsAsync() => (await Admin.GetFromJsonAsync<JsonElement>($"{Menu}/products")).GetProperty("items").ToString();

    public async Task<string> CategoriesAsync() => (await Admin.GetFromJsonAsync<JsonElement>($"{Menu}/categories")).ToString();

    public void Dispose() => F.Dispose();
}
