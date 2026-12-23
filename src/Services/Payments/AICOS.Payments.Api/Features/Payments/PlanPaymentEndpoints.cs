using AICOS.BuildingBlocks.Exceptions;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Infrastructure;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AICOS.Payments.Api.Features.Payments;

public sealed record PlanPaymentRequest(Guid? PlanId);

/// <summary><c>Reference</c> is the payOS order code, as text; the registration form sends it back with the brand data.</summary>
public sealed record PlanPaymentResponse(string Reference, decimal Amount, string CheckoutUrl, string? QrPayload, DateTime ExpiresAtUtc, bool Demo = false);

/// <summary>
/// Demo plan payments, for a machine without payOS keys where simulation is allowed (never in production unless configured): the link is
/// not at payOS, and "paid" is what the demo button says. Kept in memory, so a restart forgets them.
/// </summary>
public sealed class DemoPlanPayments
{
    private readonly ConcurrentDictionary<long, bool> _paid = new();

    public void Add(long code) => _paid[code] = false;

    public bool Contains(long code) => _paid.ContainsKey(code);

    public bool IsPaid(long code) => _paid.TryGetValue(code, out var paid) && paid;

    public bool MarkPaid(long code) => _paid.TryUpdate(code, true, false) || IsPaid(code);
}

/// <summary><c>Status</c>: <c>pending</c>, <c>paid</c> (payOS holds the full plan fee) or <c>failed</c> (the link was cancelled or expired).</summary>
/// <summary>
/// <c>PaidAmount</c>, <c>PaidAtUtc</c> and <c>TransactionReference</c> are what payOS reports for a paid link (the money received, the bank transaction
/// time and its reference); they are null while unpaid, for a demo payment and when payOS does not say.
/// </summary>
public sealed record PlanPaymentStatusResponse(string Reference, string Status, decimal Amount, decimal? PaidAmount = null, DateTime? PaidAtUtc = null, string? TransactionReference = null);

/// <summary>
/// The fee of a subscription plan, paid by bank transfer through payOS while a brand registers (no account exists yet, so both endpoints
/// are anonymous). Nothing is stored here: the amount comes from the price list of Identity, the payment link is a payOS order code of
/// its own range, and "paid" is always what payOS itself reports for that code and exactly that amount.
/// <list type="bullet">
/// <item>POST /plan-payments: creates the link for a plan and returns its QR and checkout page.</item>
/// <item>GET /plan-payments/{reference}?planId=: whether that link was paid. Also used by Identity before it accepts a registration.</item>
/// </list>
/// </summary>
public static class PlanPaymentEndpoints
{
    public const int LinkMinutes = 30;

    public static void MapPlanPaymentEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/plan-payments").WithTags("Plan payments").AllowAnonymous();
        group.MapPost("/", CreateAsync);
        group.MapGet("/{reference}", StatusAsync);
        group.MapPost("/{reference}/simulate-paid", SimulatePaidAsync);
    }

    private static async Task<PlanPaymentResponse> CreateAsync(
        PlanPaymentRequest request, IPlanCatalog plans, PayOsGateway gateway, DemoPlanPayments demo, IOptions<PaymentOptions> options, IHostEnvironment env,
        TimeProvider clock, HttpContext http, CancellationToken ct)
    {
        var plan = await FindPlanAsync(request.PlanId, plans, ct);
        var orderCode = PayOs.NewPlanCode();
        var expiresAt = clock.GetUtcNow().UtcDateTime.AddMinutes(LinkMinutes);
        http.Response.Headers.CacheControl = "no-store";
        var reference = orderCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        GatewayCheckout checkout;
        try
        {
            checkout = await gateway.CreatePlanLinkAsync(orderCode, plan.Fee, expiresAt, ct);
        }
        catch (BusinessRuleException ex) when (ex.ErrorCode == "payment.payos_not_configured" && PaymentAccess.AllowSimulation(options, env))
        {
            demo.Add(orderCode);
            return new PlanPaymentResponse(reference, plan.Fee, "https://pay.payos.vn/web/demo", "AICOS-DEMO-" + reference, expiresAt, Demo: true);
        }

        return new PlanPaymentResponse(reference, plan.Fee, checkout.CheckoutUrl, checkout.BankQrPayload, expiresAt);
    }

    private static async Task<PlanPaymentStatusResponse> StatusAsync(
        string reference, [FromQuery] Guid? planId, IPlanCatalog plans, PayOsGateway gateway, DemoPlanPayments demo, HttpContext http, CancellationToken ct)
    {
        if (!long.TryParse(reference, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var orderCode) || !PayOs.IsPlanCode(orderCode))
        {
            throw new ValidationFailedException(nameof(reference), "That is not a plan payment reference.");
        }

        var plan = await FindPlanAsync(planId, plans, ct);
        http.Response.Headers.CacheControl = "no-store";
        if (demo.Contains(orderCode))
        {
            return new PlanPaymentStatusResponse(reference, demo.IsPaid(orderCode) ? "paid" : "pending", plan.Fee);
        }

        var status = await gateway.QueryPlanAsync(orderCode, plan.Fee, ct);
        var text = status.State switch { ProviderState.Succeeded => "paid", ProviderState.Failed => "failed", _ => "pending" };
        return status.State == ProviderState.Succeeded
            ? new PlanPaymentStatusResponse(reference, text, plan.Fee, status.ReceivedAmount, status.PaidAtUtc, status.ProviderReference)
            : new PlanPaymentStatusResponse(reference, text, plan.Fee);
    }

    /// <summary>The "I have transferred" button of a demo payment. Refused for a real payOS link and wherever simulation is off.</summary>
    private static PlanPaymentStatusResponse SimulatePaidAsync(string reference, DemoPlanPayments demo, IOptions<PaymentOptions> options, IHostEnvironment env)
    {
        if (!PaymentAccess.AllowSimulation(options, env))
        {
            throw new ForbiddenException("Simulated payments are switched off here.", "payment.simulation_disabled");
        }

        if (!long.TryParse(reference, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var orderCode) || !demo.MarkPaid(orderCode))
        {
            throw new NotFoundException("Demo plan payment", reference);
        }

        return new PlanPaymentStatusResponse(reference, "paid", 0);
    }

    private static async Task<PlanFee> FindPlanAsync(Guid? planId, IPlanCatalog plans, CancellationToken ct)
    {
        if (planId is null || planId == Guid.Empty)
        {
            throw new ValidationFailedException("planId", "Pick a plan first.");
        }

        var plan = await plans.FindAsync(planId.Value, ct) ?? throw new ValidationFailedException("planId", "Gói này hiện không bán.");
        if (plan.Fee <= 0)
        {
            throw new ValidationFailedException("planId", "This plan is free: there is nothing to pay.");
        }

        return plan;
    }
}
