using AICOS.BuildingBlocks.Persistence;
using AICOS.CustomerEngagement.Api.Persistence;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.MenuCatalog.Api.Persistence;
using AICOS.Ordering.Api.Persistence;
using AICOS.Payments.Api.Persistence;
using AICOS.ReportingAnalytics.Api.Persistence;
using AICOS.TableReservation.Api.Persistence;
using AICOS.WorkforceScheduling.Api.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace AICOS.Services.IntegrationTests;

public sealed class TenantPurgeStatementTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(typeof(CustomerEngagementDbContext))]
    [InlineData(typeof(KitchenOperationsDbContext))]
    [InlineData(typeof(MenuCatalogDbContext))]
    [InlineData(typeof(OrderingDbContext))]
    [InlineData(typeof(PaymentsDbContext))]
    [InlineData(typeof(ReportingAnalyticsDbContext))]
    [InlineData(typeof(TableReservationDbContext))]
    [InlineData(typeof(WorkforceSchedulingDbContext))]
    public void Every_service_purges_its_tenant_tables_children_first(Type contextType)
    {
        var optionsType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(optionsType)!;
        builder.UseNpgsql("Host=localhost;Database=x").UseSnakeCaseNamingConvention();
        var ctor = contextType.GetConstructors().Single();
        var args = ctor.GetParameters().Select((p, i) => i == 0 ? builder.Options : null).ToArray();
        using var db = (DbContext)ctor.Invoke(args);

        var statements = TenantDataPurger.BuildStatements(db.Model);
        statements.ForEach(s => output.WriteLine(s));

        statements.Should().NotBeEmpty();
        statements.Should().OnlyContain(s => s.StartsWith("DELETE FROM \"") && s.Contains("{0}"));
        var tables = db.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") is not null && !t.IsOwned()).Select(t => t.GetTableName()!).Distinct();
        tables.Should().OnlyContain(t => statements.Any(s => s.StartsWith($"DELETE FROM \"{db.Model.GetDefaultSchema()}\".\"{t}\"")));
    }
}
