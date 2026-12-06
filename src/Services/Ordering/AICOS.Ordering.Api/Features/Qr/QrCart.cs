using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AICOS.BuildingBlocks.Caching;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.Ordering.Api.Features.Orders;
using AICOS.Ordering.Api.Services;

namespace AICOS.Ordering.Api.Features.Qr;

/// <summary>The token a table gives to the people sitting at it. It is derived from the session id and a server secret, so it needs no storage and cannot be guessed.</summary>
public sealed class GuestSessionTokens(IConfiguration configuration)
{
    private readonly byte[] _key = SHA256.HashData(Encoding.UTF8.GetBytes(
        "aicos-qr-session|" + (configuration["Ordering:Qr:SessionSecret"] ?? configuration["Jwt:SigningKey"]
            ?? throw new InvalidOperationException("Set Ordering:Qr:SessionSecret or Jwt:SigningKey."))));

    /// <summary>A token for the whole table (no guest phone): it sees every order of the session. Kept for older callers.</summary>
    public string Create(Guid sessionId)
    {
        var id = sessionId.ToString("N");
        return $"{id}.{Encode(Sign(id))}";
    }

    /// <summary>A token for one guest phone at the table: <paramref name="guestId"/> is that phone, and it sees only its own orders and cart.</summary>
    public string Create(Guid sessionId, Guid guestId)
    {
        var payload = $"{sessionId:N}.{guestId:N}";
        return $"{payload}.{Encode(Sign(payload))}";
    }

    public bool TryRead(string? token, out Guid sessionId) => TryRead(token, out sessionId, out _);

    /// <summary>Reads a token; <paramref name="guestId"/> is null for a whole-table token.</summary>
    public bool TryRead(string? token, out Guid sessionId, out Guid? guestId)
    {
        sessionId = Guid.Empty;
        guestId = null;
        var parts = (token ?? string.Empty).Split('.');
        if (parts.Length is not (2 or 3) || !Guid.TryParseExact(parts[0], "N", out var id))
        {
            return false;
        }

        Guid guest = Guid.Empty;
        if (parts.Length == 3 && !Guid.TryParseExact(parts[1], "N", out guest))
        {
            return false;
        }

        var payload = parts.Length == 3 ? $"{parts[0]}.{parts[1]}" : parts[0];
        var expected = Encode(Sign(payload));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[^1])))
        {
            return false;
        }

        sessionId = id;
        guestId = parts.Length == 3 ? guest : null;
        return true;
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private byte[] Sign(string id) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(id));
}

/// <summary>One line of a table cart as stored: what was chosen, not what it costs (the price is always read from Menu).</summary>
public sealed record QrCartLine(Guid LineId, Guid ProductId, int Quantity, string? Note, IReadOnlyList<Guid> OptionIds);

/// <summary>
/// The shared cart of a table, kept in Redis as one hash per session: field <c>m:{line}</c> holds the choice, <c>q:{line}</c> the quantity.
/// Each line is its own field and the quantity is changed with an atomic increment, so two phones at the same table cannot overwrite each other.
/// The same product with the same note and options is the same line. The cart expires after <see cref="Ttl"/> without a change.
/// </summary>
public sealed class QrCartStore(IHashStore store)
{
    public const int MaxLines = 50;
    public const int MaxQuantity = 99;
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private sealed record Meta(Guid ProductId, string? Note, List<Guid> OptionIds);

    private static string Key(Guid tenantId, Guid sessionId) => $"t:{tenantId:N}:qrcart:{sessionId:N}";

    /// <summary>
    /// The id the cart of one person at the table is kept under: a member's or a guest phone's own cart. With neither (a whole-table token from
    /// before guest phones existed) it is the session id, the one cart the table shared then.
    /// </summary>
    public static Guid CartId(Guid sessionId, Guid? memberId, Guid? guestId)
    {
        if (memberId is null && guestId is null) return sessionId;
        var owner = memberId is { } m ? $"m:{m:N}" : $"g:{guestId:N}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionId:N}|{owner}"))[..16]);
    }

    public static Guid LineIdOf(Guid productId, string? note, IEnumerable<Guid> optionIds)
    {
        var signature = $"{productId:N}|{note}|{string.Join(",", optionIds.Distinct().Order())}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(signature))[..16]);
    }

    public async Task<IReadOnlyList<QrCartLine>> GetAsync(Guid tenantId, Guid sessionId, CancellationToken ct) =>
        ToLines(await store.GetAllAsync(Key(tenantId, sessionId), ct));

    public async Task<Guid> AddAsync(Guid tenantId, Guid sessionId, Guid productId, int quantity, string? note, IEnumerable<Guid>? optionIds, CancellationToken ct)
    {
        var key = Key(tenantId, sessionId);
        var options = (optionIds ?? []).Distinct().Order().ToList();
        var lineId = LineIdOf(productId, note, options);
        var existing = await store.GetAllAsync(key, ct);
        if (!existing.ContainsKey($"m:{lineId:N}") && existing.Keys.Count(k => k.StartsWith("m:", StringComparison.Ordinal)) >= MaxLines)
        {
            throw new BusinessRuleException("qr.cart_full", $"The cart holds at most {MaxLines} different items.");
        }

        await store.SetFieldAsync(key, $"m:{lineId:N}", JsonSerializer.Serialize(new Meta(productId, note, options)), Ttl, ct);
        var total = await store.IncrementFieldAsync(key, $"q:{lineId:N}", quantity, Ttl, ct);
        if (total > MaxQuantity)
        {
            await store.SetFieldAsync(key, $"q:{lineId:N}", MaxQuantity.ToString(), Ttl, ct);
        }

        return lineId;
    }

    /// <summary>Sets the quantity of a line; 0 removes it. False when the line is not in the cart.</summary>
    public async Task<bool> SetQuantityAsync(Guid tenantId, Guid sessionId, Guid lineId, int quantity, CancellationToken ct)
    {
        var key = Key(tenantId, sessionId);
        if (!(await store.GetAllAsync(key, ct)).ContainsKey($"m:{lineId:N}"))
        {
            return false;
        }

        if (quantity <= 0)
        {
            await store.DeleteFieldsAsync(key, [$"m:{lineId:N}", $"q:{lineId:N}"], ct);
        }
        else
        {
            await store.SetFieldAsync(key, $"q:{lineId:N}", Math.Min(quantity, MaxQuantity).ToString(), Ttl, ct);
        }

        return true;
    }

    public Task ClearAsync(Guid tenantId, Guid sessionId, CancellationToken ct) => store.DeleteAsync(Key(tenantId, sessionId), ct);

    /// <summary>Empties the cart and returns what was in it, atomically: of two checkouts at the same moment only one gets the lines.</summary>
    public async Task<IReadOnlyList<QrCartLine>> TakeAsync(Guid tenantId, Guid sessionId, CancellationToken ct) =>
        ToLines(await store.TakeAllAsync(Key(tenantId, sessionId), ct));

    /// <summary>Puts lines back after a checkout that could not go through, adding to whatever was put in meanwhile.</summary>
    public async Task RestoreAsync(Guid tenantId, Guid sessionId, IReadOnlyList<QrCartLine> lines, CancellationToken ct)
    {
        var key = Key(tenantId, sessionId);
        foreach (var line in lines)
        {
            await store.SetFieldAsync(key, $"m:{line.LineId:N}", JsonSerializer.Serialize(new Meta(line.ProductId, line.Note, (line.OptionIds ?? []).ToList())), Ttl, ct);
            await store.IncrementFieldAsync(key, $"q:{line.LineId:N}", line.Quantity, Ttl, ct);
        }
    }

    /// <summary>
    /// Sets the quantity of the line made of this choice to an absolute value (0 removes it), creating the line when it is not there yet.
    /// Unlike <see cref="AddAsync"/> it can be repeated safely: sending the same request twice leaves the same cart.
    /// </summary>
    public async Task<Guid> UpsertAsync(Guid tenantId, Guid sessionId, Guid productId, int quantity, string? note, IEnumerable<Guid>? optionIds, CancellationToken ct)
    {
        var key = Key(tenantId, sessionId);
        var options = (optionIds ?? []).Distinct().Order().ToList();
        var lineId = LineIdOf(productId, note, options);
        if (quantity <= 0)
        {
            await store.DeleteFieldsAsync(key, [$"m:{lineId:N}", $"q:{lineId:N}"], ct);
            return lineId;
        }

        var existing = await store.GetAllAsync(key, ct);
        if (!existing.ContainsKey($"m:{lineId:N}") && existing.Keys.Count(k => k.StartsWith("m:", StringComparison.Ordinal)) >= MaxLines)
        {
            throw new BusinessRuleException("qr.cart_full", $"The cart holds at most {MaxLines} different items.");
        }

        await store.SetFieldAsync(key, $"m:{lineId:N}", JsonSerializer.Serialize(new Meta(productId, note, options)), Ttl, ct);
        await store.SetFieldAsync(key, $"q:{lineId:N}", Math.Min(quantity, MaxQuantity).ToString(), Ttl, ct);
        return lineId;
    }

    // The lines a checkout took out of the cart, kept under the request key until the order is saved. If the process dies between "cart taken"
    // and "order saved", the retry with the same key finds them here instead of finding an empty cart.
    public static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(30);

    private static string PendingKey(Guid tenantId, Guid sessionId, string requestKey) => $"t:{tenantId:N}:qrpending:{sessionId:N}:{requestKey}";

    private static readonly JsonSerializerOptions PendingJson = new(JsonSerializerDefaults.Web);

    public Task SavePendingAsync(Guid tenantId, Guid sessionId, string requestKey, IReadOnlyList<QrCartLine> lines, CancellationToken ct) =>
        store.SetFieldAsync(PendingKey(tenantId, sessionId, requestKey), "lines", JsonSerializer.Serialize(lines, PendingJson), PendingTtl, ct);

    /// <summary>
    /// The lines of an unfinished checkout with this key, or null. A record that cannot be read, or whose lines are not valid (no product, no quantity),
    /// is ignored as if there were none: the checkout then goes on from the cart, and never fails because of a damaged record.
    /// </summary>
    public async Task<IReadOnlyList<QrCartLine>?> GetPendingAsync(Guid tenantId, Guid sessionId, string requestKey, CancellationToken ct)
    {
        var fields = await store.GetAllAsync(PendingKey(tenantId, sessionId, requestKey), ct);
        if (!fields.TryGetValue("lines", out var json)) return null;
        try
        {
            var lines = JsonSerializer.Deserialize<List<QrCartLine>>(json, PendingJson);
            if (lines is not { Count: > 0 } || lines.Any(l => l is null || l.ProductId == Guid.Empty || l.Quantity is < 1 or > MaxQuantity)) return null;
            return lines.Select(l => l with { OptionIds = l.OptionIds ?? [] }).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task ClearPendingAsync(Guid tenantId, Guid sessionId, string requestKey, CancellationToken ct) =>
        store.DeleteAsync(PendingKey(tenantId, sessionId, requestKey), ct);

    private static IReadOnlyList<QrCartLine> ToLines(IReadOnlyDictionary<string, string> fields)
    {
        var lines = new List<QrCartLine>();
        foreach (var (name, json) in fields.Where(f => f.Key.StartsWith("m:", StringComparison.Ordinal)))
        {
            var id = name[2..];
            if (!Guid.TryParseExact(id, "N", out var lineId)
                || !fields.TryGetValue($"q:{id}", out var raw) || !int.TryParse(raw, out var quantity) || quantity <= 0)
            {
                continue;
            }

            var meta = JsonSerializer.Deserialize<Meta>(json);
            if (meta is not null)
            {
                lines.Add(new QrCartLine(lineId, meta.ProductId, Math.Min(quantity, MaxQuantity), meta.Note, meta.OptionIds));
            }
        }

        return lines.OrderBy(l => l.LineId).ToList();
    }
}

/// <summary>A cart line with name, options and price filled in from the menu; <c>Problem</c> says why it cannot be ordered right now.</summary>
public sealed record QrCartLineView(
    Guid LineId, Guid ProductId, string ProductName, int Quantity, string? Note, decimal UnitPrice, decimal TotalPrice,
    IReadOnlyList<OrderItemOptionResponse> Options, string? Problem);

/// <summary><c>Version</c> identifies what the cart holds (lines and quantities). A phone sends it back at checkout to say "this is the cart I reviewed".</summary>
public sealed record QrCartView(Guid SessionId, IReadOnlyList<QrCartLineView> Lines, int ItemCount, decimal Total, bool HasProblems, string Version = "");

public static class QrCartPricing
{
    /// <summary>A short fingerprint of the lines and quantities of a cart; the same content always gives the same value, whatever the order of the lines.</summary>
    public static string VersionOf(IEnumerable<QrCartLine> lines)
    {
        var text = string.Join("|", lines.OrderBy(l => l.LineId).Select(l => $"{l.LineId:N}:{l.Quantity}"));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))[..12]).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Prices a cart with the menu of the branch as it is now. A product that is sold out, or options that changed, are flagged, never priced from the client.</summary>
    public static QrCartView Price(Guid sessionId, IReadOnlyList<QrCartLine> lines, IReadOnlyDictionary<Guid, MenuProductInfo> menu)
    {
        var views = new List<QrCartLineView>();
        foreach (var line in lines)
        {
            if (!menu.TryGetValue(line.ProductId, out var product))
            {
                views.Add(new QrCartLineView(line.LineId, line.ProductId, "(unavailable)", line.Quantity, line.Note, 0, 0, [], "qr.item_unavailable"));
                continue;
            }

            try
            {
                var priced = OrderOptions.Resolve(product, line.OptionIds);
                var unit = product.Price + priced.Surcharge;
                views.Add(new QrCartLineView(
                    line.LineId, product.Id, product.Name, line.Quantity, line.Note, unit, unit * line.Quantity,
                    priced.Options.Select(o => new OrderItemOptionResponse(o.OptionId, o.GroupName, o.Name, o.PriceDelta)).ToList(), null));
            }
            catch (BusinessRuleException ex)
            {
                views.Add(new QrCartLineView(line.LineId, product.Id, product.Name, line.Quantity, line.Note, product.Price, 0, [], ex.ErrorCode));
            }
        }

        return new QrCartView(sessionId, views, views.Sum(v => v.Quantity), views.Where(v => v.Problem is null).Sum(v => v.TotalPrice), views.Any(v => v.Problem is not null), VersionOf(lines));
    }
}
