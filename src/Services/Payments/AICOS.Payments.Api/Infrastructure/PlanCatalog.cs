using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;

namespace AICOS.Payments.Api.Infrastructure;

/// <summary>What the Payments service needs to know about a subscription plan: how much it costs. Only the Identity service owns plans.</summary>
public sealed record PlanFee(Guid Id, string Name, decimal Fee);

/// <summary>Reads the public price list of the Identity service, so the amount of a plan payment is never taken from the caller.</summary>
public interface IPlanCatalog
{
    /// <summary>Null when the plan does not exist or is not on sale.</summary>
    Task<PlanFee?> FindAsync(Guid planId, CancellationToken cancellationToken = default);
}

internal sealed class HttpPlanCatalog(HttpClient http) : IPlanCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PlanFee?> FindAsync(Guid planId, CancellationToken cancellationToken = default)
    {
        JsonElement body;
        try
        {
            using var response = await http.GetAsync("/api/v1/identity/public/subscription-plans", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new DependencyUnavailableException("identity");
            }

            body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            throw new DependencyUnavailableException("identity");
        }

        if (body.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var row in body.EnumerateArray())
        {
            if (row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var value) && value == planId
                && row.TryGetProperty("fee", out var fee) && fee.TryGetDecimal(out var amount))
            {
                return new PlanFee(value, row.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty, amount);
            }
        }

        return null;
    }
}
