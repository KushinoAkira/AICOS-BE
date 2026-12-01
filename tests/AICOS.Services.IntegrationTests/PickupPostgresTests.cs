using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.KitchenOperations.Api;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.Ordering.Api;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AICOS.Services.IntegrationTests;

public sealed class PickupPostgresFactAttribute : FactAttribute
{
    public PickupPostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AICOS_PICKUP_TEST_CONNECTION")))
            Skip = "Run scripts/Test-PickupPostgres.ps1 for the isolated PostgreSQL cluster.";
    }
}

/// <summary>
/// Pre-order on a real PostgreSQL scratch cluster (RAM only, random loopback port, guarded like <see cref="CashPostgresTests"/>): the EF migration chain
/// applies, the per-slot advisory lock really serialises concurrent orders, and the unique index plus the request fingerprint hold when requests race.
/// Menu, vouchers and payments are test doubles; the shop clock is fixed. One host: it proves the database side, not the behaviour of several Ordering processes.
/// </summary>
public sealed class PickupPostgresTests : IAsyncLifetime
{
    private const string Orders = "/api/v1/orders";
    private static readonly DateTimeOffset Now = new(2026, 10, 26, 3, 0, 0, TimeSpan.Zero);

    private readonly FakeMenu _menu = new();
    private ServiceFactory<OrderingService, OrderingDbContext> _f = null!;
    private Guid _branch, _latte;
    private HttpClient _admin = null!;
    private readonly Guid _tenant = ServiceFactory<OrderingService, OrderingDbContext>.DefaultTenantId;

    public async Task InitializeAsync()
    {
        var connection = Environment.GetEnvironmentVariable("AICOS_PICKUP_TEST_CONNECTION") ?? throw new InvalidOperationException("Missing scratch connection.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        if (parsed.Database != "aicos_cashflow_test" || parsed.Host != "127.0.0.1" || parsed.Port == 5432 || parsed.Port == 5433)
            throw new InvalidOperationException("Refusing a non-isolated test database.");
        await using (var probe = new NpgsqlConnection(connection))
        {
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT system_identifier::text FROM pg_control_system()", probe);
            var actual = (string)(await command.ExecuteScalarAsync())!;
            actual.Should().Be(Environment.GetEnvironmentVariable("AICOS_PICKUP_TEST_CLUSTER"), "cluster guard must pass before test DDL/DML");
        }

        _f = new ServiceFactory<OrderingService, OrderingDbContext>(services =>
        {
            services.RemoveAll<IMenuCatalogClient>();
            services.AddSingleton<IMenuCatalogClient>(_menu);
            services.RemoveAll<IVoucherClient>();
            services.AddSingleton<IVoucherClient>(new FakeVouchers());
            services.RemoveAll<IPaymentClient>();
            services.AddSingleton<IPaymentClient>(new FakePayments());
        }, connection);
        _f.Clock.Now = Now;
        using (var scope = _f.Services.CreateScope())
        {
            // The whole Ordering migration chain, including the fingerprint column, on the empty scratch cluster validated above.
            await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().Database.MigrateAsync();
        }

        _branch = _f.Branches.Add(_tenant, name: "Quận 1");
        _latte = _menu.Add(_branch, "Latte", 55_000);
        _admin = _f.As(AicosRoles.BrandAdmin);
    }

    public Task DisposeAsync()
    {
        _admin?.Dispose();
        _f?.Dispose();
        return Task.CompletedTask;
    }

    private static DateTime Slot(int localHour = 11, int minute = 0) =>
        new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc).AddHours(localHour - 7).AddMinutes(minute);

    private async Task<HttpResponseMessage> PlaceAsync(HttpClient client, DateTime slot, string? key = null, int quantity = 1)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Orders}/pickup")
        {
            Content = JsonContent.Create(new { branchId = _branch, slotStartUtc = slot, items = new object[] { new { productId = _latte, quantity } } }, options: Http.Json),
        };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private async Task<int> CountOrdersAsync(DateTime slot)
    {
        using var scope = _f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrderingDbContext>().Orders.AsNoTracking().CountAsync(o => o.PickupSlotStartUtc == slot);
    }

    [PickupPostgresFact]
    public async Task The_migration_chain_applies_and_the_fingerprint_column_exists()
    {
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        applied.Should().Contain(m => m.EndsWith("OrderingPickupIdempotencyFingerprint"));
        await using var command = db.Database.GetDbConnection().CreateCommand();
        if (command.Connection!.State != System.Data.ConnectionState.Open) await command.Connection.OpenAsync();
        command.CommandText = "SELECT data_type, character_maximum_length, is_nullable FROM information_schema.columns WHERE table_schema = 'ordering' AND table_name = 'orders' AND column_name = 'idempotency_fingerprint'";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        (reader.GetString(0), reader.GetInt32(1), reader.GetString(2)).Should().Be(("character varying", 64, "YES"));
    }

    [PickupPostgresFact]
    public async Task The_kitchen_migration_chain_applies_and_the_release_column_and_index_exist()
    {
        var connection = Environment.GetEnvironmentVariable("AICOS_PICKUP_TEST_CONNECTION")!;
        using var kitchen = new ServiceFactory<KitchenOperationsService, KitchenOperationsDbContext>(null, connection);
        using var scope = kitchen.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KitchenOperationsDbContext>();
        await db.Database.MigrateAsync();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(m => m.EndsWith("KitchenPickupReleaseGate"));
        await using var command = db.Database.GetDbConnection().CreateCommand();
        if (command.Connection!.State != System.Data.ConnectionState.Open) await command.Connection.OpenAsync();
        command.CommandText = "SELECT (SELECT count(*) FROM information_schema.columns WHERE table_schema = 'kitchen' AND table_name = 'kitchen_tickets' AND column_name = 'release_at_utc' AND is_nullable = 'YES'), " +
            "(SELECT count(*) FROM pg_indexes WHERE schemaname = 'kitchen' AND indexname = 'ix_kitchen_tickets_release_at_utc')";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        (reader.GetInt64(0), reader.GetInt64(1)).Should().Be((1L, 1L));
    }

    [PickupPostgresFact]
    public async Task Twenty_customers_racing_for_the_last_place_of_a_slot_make_exactly_one_order()
    {
        (await _admin.Put($"{Orders}/pickup-slots", new { branchId = _branch, slotMinutes = 15, capacityPerSlot = 1, cutoffMinutes = 15, advanceDays = 1 })).IsSuccessStatusCode.Should().BeTrue();
        var slot = Slot(11);
        var customers = Enumerable.Range(0, 20).Select(_ => _f.As(AicosRoles.Customer, userId: Guid.NewGuid())).ToList();

        var responses = await Task.WhenAll(customers.Select(c => PlaceAsync(c, slot)));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(19);
        (await CountOrdersAsync(slot)).Should().Be(1);
        customers.ForEach(c => c.Dispose());
    }

    [PickupPostgresFact]
    public async Task A_capacity_of_three_takes_three_of_twelve_racing_customers()
    {
        (await _admin.Put($"{Orders}/pickup-slots", new { branchId = _branch, slotMinutes = 15, capacityPerSlot = 3, cutoffMinutes = 15, advanceDays = 1 })).IsSuccessStatusCode.Should().BeTrue();
        var slot = Slot(12);
        var customers = Enumerable.Range(0, 12).Select(_ => _f.As(AicosRoles.Customer, userId: Guid.NewGuid())).ToList();

        var responses = await Task.WhenAll(customers.Select(c => PlaceAsync(c, slot)));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(3);
        (await CountOrdersAsync(slot)).Should().Be(3);
        customers.ForEach(c => c.Dispose());
    }

    [PickupPostgresFact]
    public async Task Sixteen_parallel_sends_of_one_request_make_one_order_and_the_rest_get_it_back()
    {
        var customer = _f.As(AicosRoles.Customer, userId: Guid.NewGuid());
        var slot = Slot(13);

        var responses = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => PlaceAsync(customer, slot, key: "same-key")));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(15);
        var ids = new HashSet<Guid>();
        foreach (var r in responses) ids.Add((await r.Body()).Id());
        ids.Should().ContainSingle();
        (await CountOrdersAsync(slot)).Should().Be(1);
    }

    [PickupPostgresFact]
    public async Task One_key_raced_by_two_different_requests_keeps_one_order_and_refuses_the_other()
    {
        var customer = _f.As(AicosRoles.Customer, userId: Guid.NewGuid());
        var slot = Slot(14);

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => PlaceAsync(customer, slot, key: "race-key", quantity: i % 2 == 0 ? 1 : 2)));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict).Should().BeTrue();
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().BeGreaterThan(0, "the other quantity has another fingerprint");
        (await CountOrdersAsync(slot)).Should().Be(1);
    }
}
