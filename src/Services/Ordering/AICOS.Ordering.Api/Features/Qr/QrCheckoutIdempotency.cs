using System.Net;
using System.Security.Cryptography;
using System.Text;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.Ordering.Api.Domain;
using AICOS.Ordering.Api.Domain.Entities;
using AICOS.Ordering.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.Ordering.Api.Features.Qr;

/// <summary>Nothing was ordered with this request key at this table (404, <c>qr.operation_not_found</c>).</summary>
public sealed class QrOperationNotFoundException()
    : AppException("No order was placed with this request key at this table.", HttpStatusCode.NotFound, "Resource not found", "qr.operation_not_found");

/// <summary>
/// Replay protection for the table checkout, built on the existing <c>Order.IdempotencyKey</c> column (no schema change). A phone sends the same
/// <c>Idempotency-Key</c> until it knows the outcome; the same key at the same table returns the same order and never creates a second one.
/// The key is stored as a hash that includes the session, so it is scoped to one table session and can never collide with a counter or pickup key,
/// nor with the same key used at another table. Phones that send no key behave exactly as before.
/// </summary>
public static class QrCheckoutIdempotency
{
    public const string Header = "Idempotency-Key";
    public const string ReplayHeader = "Idempotent-Replay";

    /// <summary>The key the phone sent, or null when it sent none. 8 to 80 characters, as for the other request keys of the Ordering service.</summary>
    public static string? RequestKey(HttpContext http)
    {
        var raw = http.Request.Headers[Header].FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        ValidateKey(raw);
        return raw;
    }

    public static void ValidateKey(string key)
    {
        if (key.Length is < 8 or > 80) throw new ValidationFailedException(Header, "The request key must be 8 to 80 characters.");
    }

    /// <summary>What is saved in <c>Order.IdempotencyKey</c>: scoped to the session, 35 characters, so it fits the 80-character column.</summary>
    public static string StoredKey(Guid sessionId, string key) =>
        "qr:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionId:N}|{key}")))[..32].ToLowerInvariant();

    public static Task<Order?> FindAsync(OrderingDbContext db, TableSession session, string storedKey, CancellationToken ct) =>
        db.Orders.AsNoTracking().Include(o => o.Items).ThenInclude(i => i.Options).AsSplitQuery()
            .FirstOrDefaultAsync(o => o.TenantId == session.TenantId && o.TableSessionId == session.Id && o.IdempotencyKey == storedKey, ct);

    /// <summary>The same key with a different order note is a different request: refuse it instead of silently returning the old order.</summary>
    public static void EnsureSame(Order order, QrCheckoutRequest request)
    {
        static string? Norm(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        if (Norm(order.Note) != Norm(request.Note))
            throw new ConflictException("This request key was already used for a different order.", "qr.request_key_conflict");
    }
}
