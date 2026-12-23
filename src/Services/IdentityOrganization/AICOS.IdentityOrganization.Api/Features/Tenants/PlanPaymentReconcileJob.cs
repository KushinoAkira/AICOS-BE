using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Infrastructure;
using AICOS.IdentityOrganization.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AICOS.IdentityOrganization.Api.Features.Tenants;

/// <summary>
/// Links the payOS plan payment to a waiting registration once payOS says it was paid, even when the payer never came back to the registration tab.
/// Only registrations whose page named an order code are looked at, and nothing is linked unless payOS confirms the payment for the plan.
/// </summary>
public sealed class PlanPaymentReconcileJob(IdentityOrganizationDbContext db, IPlanPaymentDirectory planPayments, IOptions<SubscriptionOptions> subscriptions, TimeProvider clock, ILogger<PlanPaymentReconcileJob> logger)
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(3);

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime - Window;
        var waiting = await db.Tenants
            .Where(t => t.Status == TenantStatus.Pending && t.PendingPaymentCode != null && t.CreatedAtUtc >= since
                && (t.PaymentClaimReference == null || !t.PaymentClaimReference.StartsWith(PlanPaymentReference.Prefix)))
            .OrderBy(t => t.CreatedAtUtc).Take(50).ToListAsync(ct);

        var linked = 0;
        foreach (var tenant in waiting)
        {
            try
            {
                await BrandSelfServiceEndpoints.AttachVerifiedPaymentAsync(tenant, tenant.PendingPaymentCode!, db, planPayments, subscriptions.Value, ct);
                linked++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();   // not paid yet, or not valid for the plan: try again on the next run
                logger.LogDebug("Plan payment of registration {Tenant} not linked yet: {Reason}", tenant.Id, ex.Message);
            }
        }

        return linked;
    }
}

public sealed class PlanPaymentReconcileService(IServiceScopeFactory scopes, ILogger<PlanPaymentReconcileService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(40), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var linked = await scope.ServiceProvider.GetRequiredService<PlanPaymentReconcileJob>().RunAsync(stoppingToken);
                    if (linked > 0)
                    {
                        logger.LogInformation("Linked {Count} payOS plan payment(s) to waiting registrations", linked);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Plan payment reconcile run failed; will retry on the next tick");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }
}
