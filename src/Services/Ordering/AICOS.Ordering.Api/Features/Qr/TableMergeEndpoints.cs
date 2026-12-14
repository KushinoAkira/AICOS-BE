using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Contracts.Serving;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Features.SessionBilling;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

public sealed record MergeTablesRequest(Guid SourceSessionId, Guid? ExpectedSourceTableId, Guid? ExpectedTargetTableId);
public sealed record MergeTablesResponse(Guid SessionId, Guid TableId, string TableCode, Guid SourceSessionId, string SourceTableCode,
    int Orders, Guid OperationId, string SyncStatus);
public sealed record MergeCheckView(Guid SessionId, Guid SourceSessionId, bool Eligible, string[] Reasons, int SourceOrders, decimal SourceAmount);

/// <summary>
/// Merge two table sessions into ONE bill ("gộp bàn"): every live, unpaid order of the source session moves to the target session
/// (and to the target table), the source session closes and its table is free again. Nothing is paid, refunded or deleted; the
/// target's bill is simply built from all those orders. Kitchen learns the new table through the same durable, versioned routing journal as a
/// table transfer, so a Kitchen outage only delays the label and never loses it.
/// Refused whenever a bill is already frozen or paid on either side, a cancellation or an earlier transfer is still pending, an order is
/// already paid, or the source carries a manual session discount (remove it first). Off by default (<c>TableMerge:Enabled</c>) and needs
/// <c>TableTransfer:Enabled</c> for the journal. No schema change.
/// </summary>
public static partial class TableMergeEndpoints
{
    private static RouteGroupBuilder Gated(this RouteGroupBuilder group) => group
        .AddEndpointFilter(async (context, next) =>
        {
            var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            if (!config.GetValue<bool>("TableMerge:Enabled") || !config.GetValue<bool>("TableTransfer:Enabled")) return Results.StatusCode(503);
            var services = context.HttpContext.RequestServices;
            // These move money-bearing orders: a role in an older token is not enough, re-read the current account.
            await services.GetRequiredService<IDiscountActorVerifier>()
                .EnsureAsync(services.GetRequiredService<ICurrentUser>(), context.HttpContext.RequestAborted);
            return await next(context);
        });

    public static void MapTableMerge(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/qr/sessions/{id:guid}/merge")
            .WithTags("Table merge").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles)).Gated();
        group.MapGet("", CheckAsync);
        group.MapPost("", MergeAsync);
        var move = api.MapGroup("/qr/sessions/{id:guid}/move-orders")
            .WithTags("Table merge").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles)).Gated();
        move.MapPost("", MoveOrdersAsync);
        var items = api.MapGroup("/qr/sessions/{id:guid}/move-items")
            .WithTags("Table merge").RequireAuthorization(p => p.RequireRole(OrderAccess.CounterRoles)).Gated();
        items.MapPost("", MoveItemsAsync);
    }

    private static async Task<TableSession> ScopeAsync(Guid id, OrderingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var session = await db.TableSessions.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenant, ct) ?? throw new NotFoundException("Session", id);
        BranchAccess.EnsureCanAccess(user, session.BranchId);
        return session;
    }

    private static bool Live(Order o) => !o.IsVoided;

    /// <summary>Stable reason codes why the source cannot be merged into the target; empty when it can.</summary>
    internal static async Task<(string[] Reasons, List<Order> Moving)> ReasonsAsync(OrderingDbContext db, TableSession target, TableSession source, CancellationToken ct)
    {
        var reasons = new List<string>();
        if (target.Id == source.Id || target.TableId == source.TableId) reasons.Add("merge.same_table");
        if (!target.IsOpen || !source.IsOpen) reasons.Add("qr.session_closed");
        if (target.BranchId != source.BranchId || target.TenantId != source.TenantId) reasons.Add("merge.different_branch");
        var ids = new[] { target.Id, source.Id };
        if (await db.SessionCheckouts.AnyAsync(x => ids.Contains(x.SessionId), ct)) reasons.Add("billing.session_frozen");
        if (await Features.OrderCancellation.OrderCancellationRules.PendingSession(db, target.Id, ct)
            || await Features.OrderCancellation.OrderCancellationRules.PendingSession(db, source.Id, ct)) reasons.Add("order.cancel_pending");
        if (await db.TableTransfers.AnyAsync(x => ids.Contains(x.SessionId) && x.SyncedAtUtc == null, ct)) reasons.Add("table.transfer_pending");
        var moving = (await db.Orders.Include(o => o.Items).ThenInclude(i => i.Options).Where(o => o.TableSessionId == source.Id).ToListAsync(ct)).Where(Live).ToList();
        if (moving.Any(o => o.PaymentStatus != PaymentStatus.Unpaid || o.Status == OrderStatus.Completed || o.RefundedAmount > 0)) reasons.Add("table.transfer_paid");
        if (moving.Any(o => o.FulfillmentMode != FulfillmentModes.WholeOrder)) reasons.Add("order.cup_serving_required");
        var discount = await db.SessionDiscountEvents.AsNoTracking().Where(x => x.TenantId == source.TenantId && x.SessionId == source.Id)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        if (discount is { Value: > 0 }) reasons.Add("merge.source_discount");
        return ([.. reasons.Distinct()], moving);
    }

    private static async Task<MergeCheckView> CheckAsync(Guid id, Guid sourceSessionId, OrderingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var target = await ScopeAsync(id, db, user, ct);
        var source = await ScopeAsync(sourceSessionId, db, user, ct);
        var (reasons, moving) = await ReasonsAsync(db, target, source, ct);
        return new(target.Id, source.Id, reasons.Length == 0, reasons, moving.Count, moving.Sum(o => o.FinalAmount));
    }

    private static async Task<IResult> MergeAsync(Guid id, MergeTablesRequest request, HttpContext http, OrderingDbContext db, ICurrentUser user,
        TableTransferDispatcher dispatcher, OrderEventPublisher events, ShopTime clock, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var actor = user.UserId ?? throw new UnauthorizedException("Sign in first.");
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (request.SourceSessionId == Guid.Empty || request.ExpectedSourceTableId is null || request.ExpectedTargetTableId is null || key.Length is < 8 or > 80)
            throw new ValidationFailedException("merge", "Both sessions, both tables and an Idempotency-Key (8-80 chars) are required.");
        if (request.SourceSessionId == id) throw new ValidationFailedException(nameof(request.SourceSessionId), "Choose another table session.");

        var opId = new Guid(Convert.FromHexString(BillIdentity.Hash("merge:" + tenant + ":" + actor + ":" + key))[..16]);
        var hash = BillIdentity.Hash(JsonSerializer.Serialize(new { id, request }));

        TableSession? closedSource = null;
        var op = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            var replay = await db.TableTransfers.SingleOrDefaultAsync(x => x.Id == opId && x.TenantId == tenant, ct);
            if (replay != null)
            {
                BranchAccess.EnsureCanAccess(user, replay.BranchId);
                if (replay.ActorId != actor || replay.RequestHash != hash) throw new ConflictException("Merge key differs.", "table.merge_key_conflict");
                if (tx != null) await tx.CommitAsync(ct);
                return replay;
            }
            if (tx != null)
            {
                // Same lock keys as POS create, transfer and billing, taken in one deterministic order so two opposite merges cannot deadlock.
                foreach (var table in new[] { request.ExpectedTargetTableId.Value, request.ExpectedSourceTableId.Value }.Distinct().Order())
                    await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"aicos:counter-table:" + tenant + ":" + table}, 0))", ct);
            }
            var target = await ScopeAsync(id, db, user, ct);
            var source = await ScopeAsync(request.SourceSessionId, db, user, ct);
            if (target.TableId != request.ExpectedTargetTableId || source.TableId != request.ExpectedSourceTableId)
                throw new ConflictException("A table changed. Reload before merging.", "table.merge_stale");
            var (reasons, moving) = await ReasonsAsync(db, target, source, ct);
            if (reasons.Length > 0) throw new ConflictException("These tables cannot be merged.", reasons[0]);

            var version = Math.Max(
                await db.TableTransfers.Where(x => x.SessionId == target.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0,
                await db.TableTransfers.Where(x => x.SessionId == source.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0) + 1;
            var sourceCode = source.TableCode;
            foreach (var order in moving)
            {
                order.RequireWholeOrderOperation();
                order.AttachToTableSession(target.Id);
                order.SwitchServiceType(OrderType.DineIn, target.TableId, target.TableCode, null);
            }
            var now = clock.UtcNow;
            var groupId = source.SeatingGroupId;
            source.LeaveSeatingGroup();
            source.Close(TableSessionCloseReason.Staff, now);
            target.Touch(now);
            if (groupId is not null)
            {
                // A seating group left with one open table dissolves, so nobody keeps a one-table "group".
                var rest = await db.TableSessions.Where(x => x.TenantId == tenant && x.SeatingGroupId == groupId
                    && x.Status == TableSessionStatus.Open && x.Id != source.Id).ToListAsync(ct);
                if (rest.Count < 2) foreach (var other in rest) other.LeaveSeatingGroup();
            }
            var created = new TableTransferOperation
            {
                Id = opId, TenantId = tenant, BranchId = target.BranchId, SessionId = target.Id, ActorId = actor,
                SourceTableId = source.TableId, TargetTableId = target.TableId, TargetCode = target.TableCode, Version = version, RequestHash = hash,
                OrderIdsJson = JsonSerializer.Serialize(new TransferSnapshot(sourceCode, [.. moving.Select(o => o.Id)], source.Id)),
                CreatedAtUtc = now,
            };
            db.TableTransfers.Add(created);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            closedSource = source;
            return created;
        });
        if (closedSource is not null) await events.SessionClosedAsync(closedSource, ct);
        await dispatcher.TryAsync(op.Id, ct);
        var saved = await db.TableTransfers.AsNoTracking().SingleAsync(x => x.Id == op.Id, ct);
        var snapshot = JsonSerializer.Deserialize<TransferSnapshot>(saved.OrderIdsJson)!;
        var response = new MergeTablesResponse(saved.SessionId, saved.TargetTableId, saved.TargetCode, snapshot.MergedSessionId ?? request.SourceSessionId,
            snapshot.SourceCode, snapshot.OrderIds.Length, saved.Id, saved.SyncedAtUtc == null ? "PENDING_SYNC" : "COMPLETED");
        return Results.Json(response, statusCode: response.SyncStatus == "COMPLETED" ? 200 : 202);
    }
}
