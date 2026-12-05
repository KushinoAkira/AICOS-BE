using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AICOS.WorkforceScheduling.Api.Persistence;

/// <summary>Offline migration scaffolding only. No host, credentials, seed or live connection.</summary>
public sealed class WorkforceSchedulingDbContextDesignFactory : IDesignTimeDbContextFactory<WorkforceSchedulingDbContext>
{
    public WorkforceSchedulingDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<WorkforceSchedulingDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=aicos_offline_schema;Username=design;Timeout=1", p => p.MigrationsHistoryTable("__ef_migrations_history", "workforce"))
            .UseSnakeCaseNamingConvention().Options;
        return new WorkforceSchedulingDbContext(options);
    }
}
