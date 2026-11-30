using AICOS.KitchenOperations.Api.Domain.Enums;
using AICOS.KitchenOperations.Api.Persistence;
using AICOS.KitchenOperations.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace AICOS.KitchenOperations.Api.Features.PickupRelease;

/// <summary>
/// A paid pickup order is kept off the bar until its release time (pickup time minus <c>Kitchen:PickupLeadMinutes</c>). When that time comes this shows it
/// to the bar and creates its cup stickers, exactly like a ticket that has just been paid. Restart-safe: the ticket row holds the release time, and a ticket that
/// already has its stickers is never picked up again. Turn off with <c>Kitchen:PickupReleaseEnabled=false</c>.
/// </summary>
public sealed class PickupReleaseWorker(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock, ILogger<PickupReleaseWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!config.GetValue("Kitchen:PickupReleaseEnabled", true))
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await ReleaseDueAsync(scope.ServiceProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Pickup release deferred ({Type}); it is retried on the next round.", ex.GetType().Name);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(config.GetValue("Kitchen:PickupReleaseSeconds", 20)), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> ReleaseDueAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<KitchenOperationsDbContext>();
        var notifier = services.GetRequiredService<IKitchenNotifier>();
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await db.Tickets.Include(t => t.Items).Include(t => t.Stickers).AsSplitQuery()
            .Where(t => t.ReleaseAtUtc != null && t.ReleaseAtUtc <= now && t.IsPaid && t.Status == KitchenTicketStatus.Pending
                && t.RecoveryHoldReason == null && !t.Stickers.Any())
            .OrderBy(t => t.ReleaseAtUtc).Take(50).ToListAsync(ct);
        foreach (var ticket in due)
        {
            await TicketLookup.AnnounceAsync(ticket, notifier, clock, db, logger, ct);
        }

        return due.Count;
    }
}
