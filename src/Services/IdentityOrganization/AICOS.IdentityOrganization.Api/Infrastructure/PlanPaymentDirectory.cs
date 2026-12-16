using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>What the Payments service says about the plan fee a brand owner paid by bank transfer while registering.</summary>
public enum PlanPaymentState
{
    /// <summary>Payments does not know that reference for that plan.</summary>
    Unknown,
    Pending,
    Paid,
    Failed,
}

/// <summary>Asks the Payments service whether the payOS link behind a plan payment reference was paid in full for that plan.</summary>
public interface IPlanPaymentDirectory
{
    Task<PlanPaymentState> GetAsync(string reference, Guid planId, CancellationToken cancellationToken = default);
}

/// <summary>A plan payment reference is the payOS order code: digits only.</summary>
public static class PlanPaymentReference
{
    public const string Prefix = "payos:";

    public static bool IsPlanPaymentReference(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length is >= 10 and <= 16 && value.All(char.IsAsciiDigit);

    /// <summary>The value kept on the tenant once Payments confirmed it, so the Super Admin can tell a checked payment from a typed one.</summary>
    public static string Confirmed(string reference) => Prefix + reference;
}

internal sealed class HttpPlanPaymentDirectory(HttpClient http) : IPlanPaymentDirectory
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PlanPaymentState> GetAsync(string reference, Guid planId, CancellationToken cancellationToken = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(
                $"/api/v1/payments/plan-payments/{Uri.EscapeDataString(reference)}?planId={planId.ToString("D", CultureInfo.InvariantCulture)}", cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new DependencyUnavailableException("payments");
        }

        using (response)
        {
            if ((int)response.StatusCode is 400 or 404 or 422)
            {
                return PlanPaymentState.Unknown;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new DependencyUnavailableException("payments");
            }

            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
            var status = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("status", out var value) ? value.GetString() : null;
            return status switch
            {
                "paid" => PlanPaymentState.Paid,
                "failed" => PlanPaymentState.Failed,
                "pending" => PlanPaymentState.Pending,
                _ => PlanPaymentState.Unknown,
            };
        }
    }
}
