using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.IdentityOrganization.Api.Domain;
using AICOS.IdentityOrganization.Api.Features.Users;
using AICOS.IdentityOrganization.Api.Infrastructure;
using AICOS.IdentityOrganization.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.IdentityOrganization.Api.Features.Auth;

/// <summary>A branch the signed-in staff member may work at right now.</summary>
public sealed record MyBranchResponse(
    Guid Id,
    string Name,
    string? Address,
    bool IsHomeBranch,
    DateOnly? NextWorkDate,
    string? NextShiftName,
    TimeOnly? NextStartTime,
    TimeOnly? NextEndTime,
    int UpcomingShifts);

/// <summary>The staff member picks the branch of this device (sign-in step 2).</summary>
public sealed record SelectBranchRequest(Guid? BranchId);

/// <summary>
/// BR-05 / BR-12: a staff member works at the branches the brand scheduled them at, and the shift plan decides
/// which of those may be activated. Routes: /api/v1/identity/auth/my-branches and /auth/active-branch.
/// The active branch lives on the session, and the token is issued again with the branch of it, so every
/// service sees the same branch (BR-58).
/// </summary>
public static class BranchSelectionEndpoints
{
    public static void MapBranchSelectionEndpoints(this RouteGroupBuilder auth)
    {
        auth.MapGet("/my-branches", MyBranchesAsync).RequireAuthorization(AicosPolicies.Staff);
        auth.MapPost("/active-branch", SelectActiveBranchAsync).RequireAuthorization(AicosPolicies.Staff);
    }

    /// <summary>
    /// The branches this account may work at: the branch of the account plus every branch the person has a
    /// coming shift at (the Workforce schedule is the only truth here). A branch of another brand is never listed.
    /// </summary>
    private static async Task<List<MyBranchResponse>> MyBranchesAsync(
        IdentityOrganizationDbContext db,
        ICurrentUser currentUser,
        IWorkforceDirectory workforce,
        CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new UnauthorizedException("Bạn chưa đăng nhập.");
        var tenantId = currentUser.TenantId ?? throw new ForbiddenException("Tài khoản của bạn chưa thuộc thương hiệu nào.", "tenant.required");

        var scheduled = await GetScheduleAsync(workforce, ct);
        var home = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.BranchId).FirstOrDefaultAsync(ct);

        // The branch of the account always counts, plus the branches the person is scheduled at.
        var allowed = scheduled.Select(s => s.BranchId).ToHashSet();
        if (home is { } homeId)
        {
            allowed.Add(homeId);
        }

        if (allowed.Count == 0)
        {
            return [];
        }

        var branches = await db.Branches.AsNoTracking()
            .Where(b => allowed.Contains(b.Id) && b.TenantId == tenantId && b.Status == BranchStatus.Active)
            .OrderBy(b => b.Name)
            .ToListAsync(ct);

        return branches
            .Select(b =>
            {
                var shift = scheduled.FirstOrDefault(s => s.BranchId == b.Id);
                return new MyBranchResponse(
                    b.Id,
                    b.Name,
                    b.Address,
                    b.Id == home,
                    shift?.NextWorkDate,
                    shift?.NextShiftName,
                    shift?.NextStartTime,
                    shift?.NextEndTime,
                    shift?.UpcomingShifts ?? 0);
            })
            .OrderByDescending(b => b.IsHomeBranch)
            .ThenBy(b => b.NextWorkDate ?? DateOnly.MaxValue)
            .ThenBy(b => b.Name)
            .ToList();
    }

    /// <summary>
    /// The coming shifts of the caller. When the Workforce service cannot answer, the person keeps the branch of
    /// their own account (the one the token already carries), so a sign-in is never blocked by an outage.
    /// </summary>
    private static async Task<List<StaffBranchInfo>> GetScheduleAsync(IWorkforceDirectory workforce, CancellationToken ct)
    {
        try
        {
            return await workforce.MyBranchesAsync(ct);
        }
        catch (DependencyUnavailableException)
        {
            return [];
        }
    }

    /// <summary>
    /// Activates a branch for this device and issues a new token that carries it. Only a branch the account
    /// may work at is accepted, so nobody can point a sign-in at a branch of another brand (BR-04) or at a
    /// branch they are not scheduled at (BR-05).
    /// </summary>
    private static async Task<AuthResponse> SelectActiveBranchAsync(
        SelectBranchRequest request,
        IdentityOrganizationDbContext db,
        ICurrentUser currentUser,
        AuthTokenIssuer tokens,
        IWorkforceDirectory workforce,
        TimeProvider clock,
        CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new UnauthorizedException("Bạn chưa đăng nhập.");
        var sessionId = currentUser.SessionId
            ?? throw new ForbiddenException("Phiên đăng nhập này không có gì để đổi.", "session.required");

        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct)
            ?? throw new NotFoundException("Session", sessionId);

        var now = clock.GetUtcNow().UtcDateTime;
        if (!session.IsActive(now))
        {
            throw new UnauthorizedException("Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại.", "auth.session_expired");
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new NotFoundException("User", userId);

        var branchId = request.BranchId ?? user.BranchId
            ?? throw new ValidationFailedException(nameof(request.BranchId), "Hãy chọn chi nhánh bạn làm việc.");

        // The shift plan decides: a branch counts only while the person is scheduled there.
        var scheduled = await GetScheduleAsync(workforce, ct);
        var allowed = scheduled.Select(s => s.BranchId).ToHashSet();
        if (user.BranchId is { } homeId)
        {
            allowed.Add(homeId);
        }

        if (!allowed.Contains(branchId))
        {
            throw new ForbiddenException(
                "Bạn chưa được xếp ca ở chi nhánh này nên chưa làm việc tại đó được. Hãy nhờ quản lý chi nhánh xếp ca cho bạn.",
                "branch.not_assigned");
        }

        var branch = await db.Branches.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == branchId && b.TenantId == user.TenantId, ct);

        if (branch is null)
        {
            throw new NotFoundException("Branch", branchId);
        }

        if (branch.Status != BranchStatus.Active)
        {
            throw new ForbiddenException("Chi nhánh này đang tạm ngưng.", "branch.suspended");
        }

        session.SetActiveBranch(branchId);
        var issued = tokens.ReissueForBranch(session, user, branchId);
        await db.SaveChangesAsync(ct);

        var brandCode = user.TenantId is null
            ? null
            : await db.Tenants.AsNoTracking().Where(t => t.Id == user.TenantId).Select(t => t.Code).FirstOrDefaultAsync(ct);

        // The answer carries the branch that is active now, so the client knows where it works.
        return AuthResponse.From(issued, UserResponse.From(user) with { BranchId = branchId }, brandCode);
    }
}
