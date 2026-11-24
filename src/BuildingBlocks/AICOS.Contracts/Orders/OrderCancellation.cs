using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AICOS.Contracts.Orders;

/// <summary>
/// Reduce one order line before the Bar accepts the ticket. <see cref="Note"/> is the note Kitchen already holds for the line
/// (chosen options first, then the customer note) so Kitchen can find the ticket line without a new correlation column.
/// <see cref="BeforeQuantity"/> is the quantity both services must still agree on; any difference refuses the operation.
/// </summary>
public sealed record CancelLine(Guid ItemId, Guid ProductId, string? Note, int BeforeQuantity, int CancelQuantity);

/// <summary>
/// <see cref="Lines"/> is null for whole-order cancellation, so the serialized form (and therefore the request hash) of existing
/// whole-order operations does not change.
/// </summary>
public sealed record CancellationReservation(Guid OperationId, Guid TenantId, Guid BranchId, Guid OrderId,
    Guid ActorId, string OrderCode, string TableCode, string SourceFingerprint)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CancelLine[]? Lines { get; init; }
}

public sealed record CancellationAck(Guid OperationId, Guid TenantId, Guid BranchId, Guid OrderId,
    string RequestHash, string State, string? ReasonCode, Guid? TicketId);

public static class CancellationProtocol
{
    public static string Hash(CancellationReservation request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
}
