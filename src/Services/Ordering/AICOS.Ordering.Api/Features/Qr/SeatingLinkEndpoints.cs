using System.Data;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

public sealed record SeatingMember(Guid SessionId, Guid TableId, string TableCode);
public sealed record SeatingLinkView(Guid SessionId, Guid? GroupId, SeatingMember[] Members);
public sealed record SeatingLinkRequest(Guid TargetSessionId);

/// <summary>
/// Seat several tables together while every session keeps its own orders, Bill and payments ("liên kết chỗ ngồi").
/// Nothing here moves an order, touches Payments or Kitchen, or ends a session; it only labels open sessions of one branch
/// with a shared group id. Off by default (<c>TableSeatingLink:Enabled</c>).
/// </summary>
public static class SeatingLinkEndpoints
{
    internal const int MaxMembers = 6;

    public static void MapSeatingLink(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/qr/sessions/{id:guid}/seating-link")
            .WithTags("Seating link").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles))
            .AddEndpointFilter(async (context, next) =>
            {
                var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                if (!config.GetValue<bool>("TableSeatingLink:Enabled")) return Results.StatusCode(503);
                var services = context.HttpContext.RequestServices;
                // A role in an older token is not enough to change how tables are grouped: re-read the current account.
                await services.GetRequiredService<IDiscountActorVerifier>()
                    .EnsureAsync(services.GetRequiredService<ICurrentUser>(), context.HttpContext.RequestAborted);
                return await next(context);
            });
        group.MapGet("", ReadAsync);
        group.MapPost("", LinkAsync);
        group.MapDelete("", UnlinkAsync);
    }

    private static async Task<TableSession> ScopeAsync(Guid id, OrderingDbContext db, ICurrentUser user, bool track, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var query = track ? db.TableSessions : db.TableSessions.AsNoTracking();
        var session = await query.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant, ct) ?? throw new NotFoundException("Session", id);
        BranchAccess.EnsureCanAccess(user, session.BranchId);
        return session;
    }

    private static async Task<SeatingLinkView> ViewOfAsync(OrderingDbContext db, TableSession session, CancellationToken ct)
    {
        var groupId = session.SeatingGroupId;
        if (groupId is null || !session.IsOpen) return new(session.Id, null, []);
        var members = await db.TableSessions.AsNoTracking()
            .Where(x => x.TenantId == session.TenantId && x.SeatingGroupId == groupId && x.Status == TableSessionStatus.Open)
            .OrderBy(x => x.TableCode).Select(x => new SeatingMember(x.Id, x.TableId, x.TableCode)).ToListAsync(ct);
        // A group with a single open table is just a table again.
        return members.Count < 2 ? new(session.Id, null, []) : new(session.Id, groupId, [.. members]);
    }

    private static async Task<SeatingLinkView> ReadAsync(Guid id, OrderingDbContext db, ICurrentUser user, CancellationToken ct) =>
        await ViewOfAsync(db, await ScopeAsync(id, db, user, false, ct), ct);

    private static async Task<SeatingLinkView> LinkAsync(Guid id, SeatingLinkRequest request, OrderingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        if (request.TargetSessionId == Guid.Empty || request.TargetSessionId == id)
            throw new ValidationFailedException(nameof(request.TargetSessionId), "Choose another table session.");
        var source = await ScopeAsync(id, db, user, true, ct);
        var target = await ScopeAsync(request.TargetSessionId, db, user, true, ct);
        return await SeatingLinkLock.RunAsync(db, source.TenantId, source.BranchId, async () =>
        {
            if (db.Database.IsRelational()) { await db.Entry(source).ReloadAsync(ct); await db.Entry(target).ReloadAsync(ct); }
            if (!source.IsOpen || !target.IsOpen) throw new ConflictException("Both tables need an open session.", "seating.session_closed");
            if (source.BranchId != target.BranchId) throw new ConflictException("The tables belong to different branches.", "seating.different_branch");
            if (source.TableId == target.TableId) throw new ConflictException("Choose a different table.", "seating.same_table");

            var groupId = source.SeatingGroupId ?? target.SeatingGroupId ?? Guid.NewGuid();
            if (source.SeatingGroupId is { } a && target.SeatingGroupId is { } b && a == b)
                return await ViewOfAsync(db, source, ct); // already together: replay is a no-op
            if (source.SeatingGroupId is not null && target.SeatingGroupId is not null)
                throw new ConflictException("Both tables already belong to different groups. Unlink one first.", "seating.already_linked");

            var open = await db.TableSessions.CountAsync(x => x.TenantId == source.TenantId && x.SeatingGroupId == groupId
                && x.Status == TableSessionStatus.Open, ct);
            var adding = (source.SeatingGroupId is null ? 1 : 0) + (target.SeatingGroupId is null ? 1 : 0);
            if (open + adding > MaxMembers) throw new ConflictException($"A group holds at most {MaxMembers} tables.", "seating.group_full");

            source.JoinSeatingGroup(groupId);
            target.JoinSeatingGroup(groupId);
            await db.SaveChangesAsync(ct);
            return await ViewOfAsync(db, source, ct);
        }, ct);
    }

    private static async Task<SeatingLinkView> UnlinkAsync(Guid id, OrderingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var session = await ScopeAsync(id, db, user, true, ct);
        return await SeatingLinkLock.RunAsync(db, session.TenantId, session.BranchId, async () =>
        {
            if (db.Database.IsRelational()) await db.Entry(session).ReloadAsync(ct);
            var groupId = session.SeatingGroupId;
            if (groupId is null) return new SeatingLinkView(session.Id, null, []);
            session.LeaveSeatingGroup();
            // A group that would be left with one open table dissolves, so no one keeps a one-table "group".
            var rest = await db.TableSessions.Where(x => x.TenantId == session.TenantId && x.SeatingGroupId == groupId
                && x.Status == TableSessionStatus.Open && x.Id != session.Id).ToListAsync(ct);
            if (rest.Count < 2) foreach (var other in rest) other.LeaveSeatingGroup();
            await db.SaveChangesAsync(ct);
            return new SeatingLinkView(session.Id, null, []);
        }, ct);
    }
}

/// <summary>One lock per branch for link changes, so two cashiers cannot build the same group in opposite directions.</summary>
internal static class SeatingLinkLock
{
    public static Task<T> RunAsync<T>(OrderingDbContext db, Guid tenant, Guid branch, Func<Task<T>> action, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (!db.Database.IsRelational()) return await action();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var key = $"aicos:seating-link:{tenant}:{branch}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
            var result = await action();
            await transaction.CommitAsync(ct);
            return result;
        });
}
