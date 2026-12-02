namespace AICOS.BuildingBlocks.Security;

/// <summary>The authenticated caller of the current request (resolved from the JWT).</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    Guid? UserId { get; }
    string? Name { get; }
    string? Role { get; }

    /// <summary>Tenant (brand) the user belongs to. Null for the SuperAdmin and anonymous callers.</summary>
    Guid? TenantId { get; }

    /// <summary>Branch the user is assigned to. Null for chain-wide roles (BrandAdmin) and customers.</summary>
    Guid? BranchId { get; }

    /// <summary>The sign-in this request belongs to (the <c>sid</c> claim), so a device can be told apart from the others.</summary>
    Guid? SessionId { get; }

    bool IsInRole(string role);
}

internal sealed class CurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private System.Security.Claims.ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public Guid? UserId => ParseGuid(AicosClaimTypes.UserId);

    public string? Name => Principal?.FindFirst(AicosClaimTypes.Name)?.Value;

    public string? Role => Principal?.FindFirst(AicosClaimTypes.Role)?.Value;

    public Guid? TenantId => ParseGuid(AicosClaimTypes.TenantId);

    public Guid? BranchId => ParseGuid(AicosClaimTypes.BranchId);

    public Guid? SessionId => ParseGuid(AicosClaimTypes.SessionId);

    public bool IsInRole(string role) => Principal?.IsInRole(role) == true;

    private Guid? ParseGuid(string claimType) =>
        Guid.TryParse(Principal?.FindFirst(claimType)?.Value, out var id) ? id : null;
}
