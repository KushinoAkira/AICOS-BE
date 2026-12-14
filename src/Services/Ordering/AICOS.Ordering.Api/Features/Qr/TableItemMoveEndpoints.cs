using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.Contracts.Billing;
using AICOS.Contracts.Serving;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Persistence;
using AICOS.Ordering.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

public sealed record MoveItemLine(Guid ItemId, int Quantity);
public sealed record MoveItemsRequest(MoveItemLine[]? Lines, Guid? ExpectedSourceTableId, Guid? TargetSessionId, Guid? ExpectedTargetTableId, string? TargetQrToken);
public sealed record MoveItemsResponse(Guid SourceSessionId, string SourceTableCode, Guid TargetSessionId, Guid TableId, string TableCode,
    int Units, int Orders, bool OpenedTarget, Guid OperationId, string SyncStatus);

/// <summary>
/// "Tách món sang bàn khác": the cashier picks served items (or some units of them) of a table and they leave for another table with its own
/// bill. For each order that loses only part of its lines a NEW order is made at the target with those lines (prices, options and notes kept,
/// served and unpaid like the original); an order whose lines all leave simply moves. The new order's Kitchen ticket comes from the durable
/// admission outbox, already marked delivered, so the bar makes nothing again. Journalled like a transfer (kind MOVE_ITEMS) so it is audited,
/// idempotent, and blocks other transfers of the session until the Kitchen has the new tickets. Only served, unpaid, whole-order, undiscounted
/// orders can be split; at least one unit must stay. Same flag as the merge (<c>TableMerge:Enabled</c>) and it needs
/// <c>KitchenAdmission:CaptureEnabled</c>; no schema change.
/// </summary>
public static partial class TableMergeEndpoints
{
    private static async Task<IResult> MoveItemsAsync(Guid id, MoveItemsRequest request, HttpContext http, OrderingDbContext db, ICurrentUser user,
        ITableQrClient tables, TableTransferDispatcher dispatcher, IConfiguration config, OrderEventPublisher events, ShopTime clock, CancellationToken ct)
    {
        var tenant = TenantScope.Require(user);
        var actor = user.UserId ?? throw new UnauthorizedException("Sign in first.");
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        var lines = request.Lines ?? [];
        var toSession = request.TargetSessionId is { } s && s != Guid.Empty;
        var toFree = !string.IsNullOrWhiteSpace(request.TargetQrToken);
        if (lines.Length is 0 or > 100 || lines.Select(l => l.ItemId).Distinct().Count() != lines.Length || lines.Any(l => l.Quantity is < 1 or > 99)
            || request.ExpectedSourceTableId is null || toSession == toFree || key.Length is < 8 or > 80
            || toSession && request.ExpectedTargetTableId is null || toFree && request.TargetQrToken!.Length > 200)
            throw new ValidationFailedException("move", "Lines, the source table, one target (open table or free table) and an Idempotency-Key (8-80 chars) are required.");
        if (toSession && request.TargetSessionId == id) throw new ValidationFailedException(nameof(request.TargetSessionId), "Choose another table.");
        // The new tickets are made by the durable admission; without it the legacy path would send the served drinks to the bar again.
        if (!config.GetValue<bool>("KitchenAdmission:CaptureEnabled")) throw new ConflictException("Kitchen admission is off.", "split.admission_off");

        TableQrInfo? freeTable = null;
        if (toFree)
        {
            freeTable = await tables.LookupAsync(request.TargetQrToken!, ct) ?? throw new NotFoundException("Target table", request.TargetQrToken);
            if (freeTable.TenantId != tenant) throw new ForbiddenException("Another brand.");
            BranchAccess.EnsureCanAccess(user, freeTable.BranchId);
        }

        var opId = new Guid(Convert.FromHexString(BillIdentity.Hash("move-items:" + tenant + ":" + actor + ":" + key))[..16]);
        var hash = BillIdentity.Hash(JsonSerializer.Serialize(new { id, request = request with { Lines = lines.OrderBy(l => l.ItemId).ToArray() } }));
        var made = new List<Order>();

        var created = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            made.Clear();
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
            var liveOrders = (await db.Orders.Include(o => o.Items).ThenInclude(i => i.Options).Where(o => o.TableSessionId == source.Id).ToListAsync(ct)).Where(Live).ToList();
            var byItem = liveOrders.SelectMany(o => o.Items.Select(i => (Order: o, Item: i))).ToDictionary(x => x.Item.Id);
            var wantedLines = lines.Where(l => byItem.ContainsKey(l.ItemId)).ToList();
            if (wantedLines.Count != lines.Length || wantedLines.Any(l => l.Quantity > byItem[l.ItemId].Item.Quantity)) reasons.Add("move.item_not_found");
            var touched = wantedLines.Select(l => byItem[l.ItemId].Order).Distinct().ToList();
            if (touched.Any(o => o.PaymentStatus != AICOS.Ordering.Api.Domain.Enums.PaymentStatus.Unpaid || o.RefundedAmount > 0)) reasons.Add("table.transfer_paid");
            if (touched.Any(o => o.FulfillmentMode != FulfillmentModes.WholeOrder)) reasons.Add("order.cup_serving_required");
            if (touched.Any(o => o.DeliveredAtUtc is null)) reasons.Add("split.not_served");
            if (touched.Any(o => !string.IsNullOrWhiteSpace(o.PromotionCode) || o.DiscountAmount > 0)) reasons.Add("split.order_discount");
            var discount = await db.SessionDiscountEvents.AsNoTracking().Where(x => x.TenantId == tenant && x.SessionId == source.Id)
                .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            if (discount is { Value: > 0 }) reasons.Add("merge.source_discount");
            if (reasons.Count == 0 && wantedLines.Sum(l => l.Quantity) >= liveOrders.Sum(o => o.Items.Sum(i => i.Quantity))) reasons.Add("move.all_orders");
            if (reasons.Count > 0) throw new ConflictException("These items cannot be moved.", reasons.Distinct().First());

            if (opened)
            {
                db.TableSessions.Add(target);
                await db.SaveChangesAsync(ct);
            }
            var version = Math.Max(
                await db.TableTransfers.Where(x => x.SessionId == source.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0,
                opened ? 0 : await db.TableTransfers.Where(x => x.SessionId == target.Id).Select(x => (long?)x.Version).MaxAsync(ct) ?? 0) + 1;
            var moved = new List<Guid>();
            foreach (var order in touched)
            {
                var picked = wantedLines.Where(l => byItem[l.ItemId].Order == order).Select(l => (l.ItemId, l.Quantity)).ToList();
                if (order.Items.All(i => picked.Any(p => p.ItemId == i.Id && p.Quantity == i.Quantity)))
                {
                    // Every unit of the order leaves: the order itself moves (same code, same ticket), as in "chuyển đơn".
                    order.AttachToTableSession(target.Id);
                    order.SwitchServiceType(AICOS.Ordering.Api.Domain.Enums.OrderType.DineIn, target.TableId, target.TableCode, null);
                    moved.Add(order.Id);
                }
                else
                {
                    var copy = order.SplitOffServed(picked, target.Id, target.TableId, target.TableCode, now);
                    db.Orders.Add(copy);
                    made.Add(copy);
                    moved.Add(copy.Id);
                }
            }
            source.Touch(now);
            target.Touch(now);
            var op = new TableTransferOperation
            {
                Id = opId, TenantId = tenant, BranchId = target.BranchId, SessionId = target.Id, ActorId = actor,
                SourceTableId = source.TableId, TargetTableId = target.TableId, TargetCode = target.TableCode, Version = version, RequestHash = hash,
                OrderIdsJson = JsonSerializer.Serialize(new TransferSnapshot(source.TableCode, [.. moved], null, "MOVE_ITEMS", source.Id, opened)),
                CreatedAtUtc = now,
            };
            db.TableTransfers.Add(op);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return op;
        });

        foreach (var copy in made) await events.ChangedAsync(copy, "Changed", ct);
        await dispatcher.TryAsync(created.Id, ct);
        var saved = await db.TableTransfers.AsNoTracking().SingleAsync(x => x.Id == created.Id, ct);
        var snapshot = JsonSerializer.Deserialize<TransferSnapshot>(saved.OrderIdsJson)!;
        var units = await db.Orders.Where(o => snapshot.OrderIds.Contains(o.Id)).SelectMany(o => o.Items).SumAsync(i => (int?)i.Quantity, ct) ?? 0;
        var response = new MoveItemsResponse(snapshot.SourceSessionId ?? id, snapshot.SourceCode, saved.SessionId, saved.TargetTableId, saved.TargetCode,
            units, snapshot.OrderIds.Length, snapshot.OpenedTarget, saved.Id, saved.SyncedAtUtc == null ? "PENDING_SYNC" : "COMPLETED");
        return Results.Json(response, statusCode: response.SyncStatus == "COMPLETED" ? 200 : 202);
    }
}
