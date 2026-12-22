using AICOS.BuildingBlocks.Messaging;
using AICOS.Contracts.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace AICOS.BuildingBlocks.Persistence;

/// <summary>
/// Removes everything one service keeps for a brand: every table with a TenantId column, and the child tables hanging off them.
/// Works from the EF model, so a new table is covered without touching this code.
/// </summary>
public static class TenantDataPurger
{
    private const string TenantProperty = "TenantId";

    public static async Task<int> PurgeAsync(DbContext db, Guid tenantId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return 0;
        }

        var statements = BuildStatements(db.Model);
        if (statements.Count == 0)
        {
            return 0;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var removed = 0;
            foreach (var sql in statements)
            {
                removed += await db.Database.ExecuteSqlRawAsync(sql, [tenantId], ct);
            }

            await tx.CommitAsync(ct);
            return removed;
        });
    }

    /// <summary>One DELETE per table, children before the tables they point at.</summary>
    public static List<string> BuildStatements(IModel model)
    {
        var scoped = new List<(IEntityType Type, string Where)>();
        foreach (var type in model.GetEntityTypes().Where(t => t.GetTableName() is not null && !t.IsOwned()))
        {
            var where = ScopeOf(type, [type]);
            if (where is not null)
            {
                scoped.Add((type, where));
            }
        }

        var remaining = scoped.ToList();
        var ordered = new List<(IEntityType Type, string Where)>();
        while (remaining.Count > 0)
        {
            var leaves = remaining.Where(r => !remaining.Any(o => o.Type != r.Type
                && o.Type.GetForeignKeys().Any(fk => fk.PrincipalEntityType == r.Type && fk.DeclaringEntityType != fk.PrincipalEntityType))).ToList();
            if (leaves.Count == 0)
            {
                leaves = [remaining[0]];
            }

            ordered.AddRange(leaves);
            remaining.RemoveAll(leaves.Contains);
        }

        return ordered.Select(o => $"DELETE FROM {Table(o.Type)} WHERE {o.Where}").Distinct().ToList();
    }

    private static string? ScopeOf(IEntityType type, List<IEntityType> path)
    {
        var tenant = type.FindProperty(TenantProperty);
        if (tenant is not null)
        {
            return $"{Table(type)}.{Column(type, tenant)} = {{0}}";
        }

        foreach (var fk in type.GetForeignKeys())
        {
            var parent = fk.PrincipalEntityType;
            if (fk.Properties.Count != 1 || path.Contains(parent) || parent.GetTableName() is null)
            {
                continue;
            }

            var inner = ScopeOf(parent, [.. path, parent]);
            if (inner is null)
            {
                continue;
            }

            var key = fk.PrincipalKey.Properties[0];
            return $"{Table(type)}.{Column(type, fk.Properties[0])} IN (SELECT {Table(parent)}.{Column(parent, key)} FROM {Table(parent)} WHERE {inner})";
        }

        return null;
    }

    private static string Table(IEntityType type) =>
        type.GetSchema() is { } schema ? $"{Quote(schema)}.{Quote(type.GetTableName()!)}" : Quote(type.GetTableName()!);

    private static string Column(IEntityType type, IProperty property) =>
        Quote(property.GetColumnName(StoreObjectIdentifier.Table(type.GetTableName()!, type.GetSchema())) ?? property.Name);

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}

/// <summary>Identity -> every service: a brand was deleted, so remove what this service keeps for it.</summary>
public sealed class TenantDeletedPurgeHandler<TDbContext>(TDbContext db, ILogger<TenantDeletedPurgeHandler<TDbContext>> logger)
    : IIntegrationEventHandler<TenantDeletedEvent>
    where TDbContext : DbContext
{
    public async Task HandleAsync(TenantDeletedEvent @event, CancellationToken cancellationToken)
    {
        var removed = await TenantDataPurger.PurgeAsync(db, @event.TenantId, cancellationToken);
        logger.LogInformation("Brand {TenantId} deleted: removed {Rows} rows from {Context}.", @event.TenantId, removed, typeof(TDbContext).Name);
    }
}
