using AICOS.BuildingBlocks.Exceptions;
using AICOS.Payments.Api.Domain;
using AICOS.Payments.Api.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AICOS.Payments.Api.Features.Payments;

public sealed record PlanPaymentRequest(Guid? PlanId);

/// <summary><c>Reference</c> is the payOS order code, as text; the registration form sends it back with the brand data.</summary>
public sealed record PlanPaymentResponse(string Reference, decimal Amount, string CheckoutUrl, string? QrPayload, DateTime ExpiresAtUtc);

/// <summary><c>Status</c>: <c>pending</c>, <c>paid</c> (payOS holds the full plan fee) or <c>failed</c> (the link was cancelled or expired).</summary>
public sealed record PlanPaymentStatusResponse(string Reference, string Status, decimal Amount);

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
    }

    private static async Task<PlanPaymentResponse> CreateAsync(
        PlanPaymentRequest request, IPlanCatalog plans, PayOsGateway gateway, TimeProvider clock, HttpContext http, CancellationToken ct)
    {
        var plan = await FindPlanAsync(request.PlanId, plans, ct);
        var orderCode = PayOs.NewPlanCode();
        var expiresAt = clock.GetUtcNow().UtcDateTime.AddMinutes(LinkMinutes);
        var checkout = await gateway.CreatePlanLinkAsync(orderCode, plan.Fee, expiresAt, ct);
        http.Response.Headers.CacheControl = "no-store";
        return new PlanPaymentResponse(orderCode.ToString(System.Globalization.CultureInfo.InvariantCulture), plan.Fee, checkout.CheckoutUrl, checkout.BankQrPayload, expiresAt);
    }

    private static async Task<PlanPaymentStatusResponse> StatusAsync(
        string reference, [FromQuery] Guid? planId, IPlanCatalog plans, PayOsGateway gateway, HttpContext http, CancellationToken ct)
    {
        if (!long.TryParse(reference, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var orderCode) || !PayOs.IsPlanCode(orderCode))
        {
            throw new ValidationFailedException(nameof(reference), "That is not a plan payment reference.");
        }

        var plan = await FindPlanAsync(planId, plans, ct);
        var status = await gateway.QueryPlanAsync(orderCode, plan.Fee, ct);
        http.Response.Headers.CacheControl = "no-store";
        var text = status.State switch { ProviderState.Succeeded => "paid", ProviderState.Failed => "failed", _ => "pending" };
        return new PlanPaymentStatusResponse(reference, text, plan.Fee);
    }

    private static async Task<PlanFee> FindPlanAsync(Guid? planId, IPlanCatalog plans, CancellationToken ct)
    {
        if (planId is null || planId == Guid.Empty)
        {
            throw new ValidationFailedException("planId", "Pick a plan first.");
        }

        var plan = await plans.FindAsync(planId.Value, ct) ?? throw new ValidationFailedException("planId", "That plan is not on sale.");
        if (plan.Fee <= 0)
        {
            throw new ValidationFailedException("planId", "This plan is free: there is nothing to pay.");
        }

        return plan;
    }
}
