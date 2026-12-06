using System.Net.Http.Json;
using System.Text.Json;

namespace AICOS.Ordering.Api.Services;

/// <summary>What Payment says about the money of one order. Read-only: it never starts, queries or cancels a payment.</summary>
public sealed record OrderPaymentState(bool HasPendingPayments, decimal NetReceived, bool HasUnresolvedRefunds)
{
    /// <summary>Any payment attempt that holds or may still bring money fixes the amount of the order.</summary>
    public bool HoldsAmount => HasPendingPayments || NetReceived != 0 || HasUnresolvedRefunds;
}

/// <summary>Payment Service: lets Ordering refuse to change the amount of an order that a payment already depends on.</summary>
public interface IOrderPaymentProbe
{
    /// <summary>Throws <c>DependencyUnavailableException</c> when Payment cannot be reached: callers must fail closed.</summary>
    Task<OrderPaymentState> ReadAsync(Guid orderId, CancellationToken ct);
}

internal sealed class HttpOrderPaymentProbe(HttpClient http) : IOrderPaymentProbe
{
    public async Task<OrderPaymentState> ReadAsync(Guid orderId, CancellationToken ct)
    {
        using var response = await ServiceCall.SendAsync(
            "payment", () => http.GetAsync($"/api/v1/payments/orders/{orderId}/settlement", ct), ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await ServiceCall.ErrorAsync("payment", "payment.unavailable", response, ct);
        }

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ServiceCall.Json, ct);
        return new OrderPaymentState(
            body.GetProperty("hasPendingPayments").GetBoolean(),
            body.GetProperty("netReceived").GetDecimal(),
            body.GetProperty("hasUnresolvedRefunds").GetBoolean());
    }
}
