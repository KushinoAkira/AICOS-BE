using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AICOS.IdentityOrganization.Api.Persistence;

/// <summary>Offline migration scaffolding only. No host, credentials, seed or live connection.</summary>
public sealed class IdentityOrganizationDbContextDesignFactory : IDesignTimeDbContextFactory<IdentityOrganizationDbContext>
{
    public IdentityOrganizationDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<IdentityOrganizationDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=aicos_offline_schema;Username=design;Timeout=1", p => p.MigrationsHistoryTable("__ef_migrations_history", "identity"))
            .UseSnakeCaseNamingConvention().Options;
        return new IdentityOrganizationDbContext(options);
    }
}
