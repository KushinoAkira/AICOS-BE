using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Contracts.Serving;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Domain.Enums;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

/// <summary>Move the chosen orders (rounds) of a session to another table: an open table's session, or a free table that gets a new session.</summary>
public sealed record MoveOrdersRequest(Guid[]? OrderIds, Guid? ExpectedSourceTableId, Guid? TargetSessionId, Guid? ExpectedTargetTableId, string? TargetQrToken);
public sealed record MoveOrdersResponse(Guid SourceSessionId, string SourceTableCode, Guid TargetSessionId, Guid TableId, string TableCode,
    int Orders, bool OpenedTarget, Guid OperationId, string SyncStatus);

/// <summary>
/// "Tách đơn sang bàn khác": the cashier picks whole orders of a table and they leave for another table with its own bill. Orders keep their
/// identity, price and Kitchen ticket; only the session (and so the bill) and the table label change, announced to Kitchen through the same
/// durable, versioned journal as a table transfer. At least one live order must stay behind (to move everything use a transfer or a merge).
/// Same refusals as a merge: a bill frozen or paid on either side, a pending cancellation or transfer, a paid order, per-cup serving, a manual
/// session discount on the source. One flag with the merge (<c>TableMerge:Enabled</c>); no schema change.
/// </summary>
public static partial class TableMergeEndpoints
{
    private static async Task<IResult> MoveOrdersAsync(Guid id, MoveOrdersRequest request, HttpContext http, OrderingDbContext db, ICurrentUser user,
        ITableQrClient tables, TableTransferDispatcher dispatcher, ShopTime clock, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var actor = user.UserId ?? throw new UnauthorizedException("Sign in first.");
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        var wanted = request.OrderIds?.Distinct().ToArray() ?? [];
        var toSession = request.TargetSessionId is { } s && s != Guid.Empty;
        var toFree = !string.IsNullOrWhiteSpace(request.TargetQrToken);
        if (wanted.Length is 0 or > 100 || request.ExpectedSourceTableId is null || toSession == toFree || key.Length is < 8 or > 80
            || toSession && request.ExpectedTargetTableId is null || toFree && request.TargetQrToken!.Length > 200)
            throw new ValidationFailedException("move", "Orders, the source table, one target (open table or free table) and an Idempotency-Key (8-80 chars) are required.");
        if (toSession && request.TargetSessionId == id) throw new ValidationFailedException(nameof(request.TargetSessionId), "Choose another table.");

        TableQrInfo? freeTable = null;
        if (toFree)
        {
            freeTable = await tables.LookupAsync(request.TargetQrToken!, ct) ?? throw new NotFoundException("Target table", request.TargetQrToken);
            if (freeTable.TenantId != tenant) throw new ForbiddenException("Another brand.");
            BranchAccess.EnsureCanAccess(user, freeTable.BranchId);
        }

        var opId = new Guid(Convert.FromHexString(BillIdentity.Hash("move:" + tenant + ":" + actor + ":" + key))[..16]);
        var hash = BillIdentity.Hash(JsonSerializer.Serialize(new { id, request = request with { OrderIds = wanted.Order().ToArray() } }));

        var created = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            var replay = await db.TableTransfers.SingleOrDefaultAsync(x => x.Id == opId && x.TenantId == tenant, ct);
            if (replay != null)
            {
                BranchAccess.EnsureCanAccess(user, replay.BranchId);
                if (replay.ActorId != actor || replay.RequestHash != hash) throw new ConflictException("Move key differs.", "table.move_key_conflict");
                if (tx != null) await tx.CommitAsync(ct);
                return replay;
            }
            var targetTableId = freeTable?.TableId ?? request.ExpectedTargetTableId!.Value;
            if (tx != null)
                foreach (var table in new[] { request.ExpectedSourceTableId.Value, targetTableId }.Distinct().Order())
                    await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"aicos:counter-table:" + tenant + ":" + table}, 0))", ct);

            var source = await ScopeAsync(id, db, user, ct);
            if (source.TableId != request.ExpectedSourceTableId) throw new ConflictException("A table changed. Reload before moving.", "table.merge_stale");
            var now = clock.UtcNow;
            TableSession target;
            var opened = false;
            if (freeTable != null)
            {
                if (freeTable.BranchId != source.BranchId) throw new ConflictException("The tables belong to different branches.", "merge.different_branch");
                if (freeTable.TableId == source.TableId) throw new ConflictException("Choose another table.", "merge.same_table");
                if (!freeTable.CanOrder || await db.TableSessions.AnyAsync(s => s.TenantId == tenant && s.TableId == freeTable.TableId
                    && s.Status == TableSessionStatus.Open, ct))
                    throw new ConflictException("Target is unavailable.", "table.target_occupied");
                target = new TableSession(tenant, source.BranchId, freeTable.TableId, freeTable.TableCode, now);
                opened = true;
            }
            else
            {
                target = await ScopeAsync(request.TargetSessionId!.Value, db, user, ct);
                if (target.TableId != request.ExpectedTargetTableId) throw new ConflictException("A table changed. Reload before moving.", "table.merge_stale");
            }

            var reasons = new List<string>();
            if (!source.IsOpen || !target.IsOpen) reasons.Add("qr.session_closed");
            if (target.Id == source.Id || target.TableId == source.TableId) reasons.Add("merge.same_table");
            if (target.BranchId != source.BranchId || target.TenantId != source.TenantId) reasons.Add("merge.different_branch");
            var sessionIds = opened ? new[] { source.Id } : new[] { source.Id, target.Id };
            if (await db.SessionCheckouts.AnyAsync(x => sessionIds.Contains(x.SessionId), ct)) reasons.Add("billing.session_frozen");
            foreach (var sid in sessionIds)
                if (await Features.OrderCancellation.OrderCancellationRules.PendingSession(db, sid, ct)) { reasons.Add("order.cancel_pending"); break; }
            if (await db.TableTransfers.AnyAsync(x => sessionIds.Contains(x.SessionId) && x.SyncedAtUtc == null, ct)) reasons.Add("table.transfer_pending");
            var live = (await db.Orders.Where(o => o.TableSessionId == source.Id).ToListAsync(ct)).Where(Live).ToList();
            var moving = live.Where(o => wanted.Contains(o.Id)).ToList();
            if (moving.Count != wanted.Length) reasons.Add("move.order_not_found");
            else if (moving.Count == live.Count) reasons.Add("move.all_orders");
            if (moving.Any(o => o.PaymentStatus != PaymentStatus.Unpaid || o.Status == OrderStatus.Completed || o.RefundedAmount > 0)) reasons.Add("table.transfer_paid");
            if (moving.Any(o => o.FulfillmentMode != FulfillmentModes.WholeOrder)) reasons.Add("order.cup_serving_required");
            var discount = await db.SessionDiscountEvents.AsNoTracking().Where(x => x.TenantId == tenant && x.SessionId == source.Id)
                .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            if (discount is { Value: > 0 }) reasons.Add("merge.source_discount");
            if (reasons.Count > 0) throw new ConflictException("These orders cannot be moved.", reasons.Distinct().First());

            if (opened)
            {
                // The guard that protects bills re-reads the target session, so it must exist before the orders move to it.
                db.TableSessions.Add(target);
                await db.SaveChangesAsync(ct);
            }
            var version = Math.Max(
                await db.TableTransfers.Where(x => x.SessionId == source.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0,
                opened ? 0 : await db.TableTransfers.Where(x => x.SessionId == target.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0) + 1;
            foreach (var order in moving)
            {
                order.RequireWholeOrderOperation();
                order.AttachToTableSession(target.Id);
                order.SwitchServiceType(OrderType.DineIn, target.TableId, target.TableCode, null);
            }
            source.Touch(now);
            target.Touch(now);
            var op = new TableTransferOperation
            {
                Id = opId, TenantId = tenant, BranchId = target.BranchId, SessionId = target.Id, ActorId = actor,
                SourceTableId = source.TableId, TargetTableId = target.TableId, TargetCode = target.TableCode, Version = version, RequestHash = hash,
                OrderIdsJson = JsonSerializer.Serialize(new TransferSnapshot(source.TableCode, [.. moving.Select(o => o.Id)], null, "MOVE_ORDERS", source.Id, opened)),
                CreatedAtUtc = now,
            };
            db.TableTransfers.Add(op);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return op;
        });

        await dispatcher.TryAsync(created.Id, ct);
        var saved = await db.TableTransfers.AsNoTracking().SingleAsync(x => x.Id == created.Id, ct);
        var snapshot = JsonSerializer.Deserialize<TransferSnapshot>(saved.OrderIdsJson)!;
        var response = new MoveOrdersResponse(snapshot.SourceSessionId ?? id, snapshot.SourceCode, saved.SessionId, saved.TargetTableId, saved.TargetCode,
            snapshot.OrderIds.Length, snapshot.OpenedTarget, saved.Id, saved.SyncedAtUtc == null ? "PENDING_SYNC" : "COMPLETED");
        return Results.Json(response, statusCode: response.SyncStatus == "COMPLETED" ? 200 : 202);
    }
}
