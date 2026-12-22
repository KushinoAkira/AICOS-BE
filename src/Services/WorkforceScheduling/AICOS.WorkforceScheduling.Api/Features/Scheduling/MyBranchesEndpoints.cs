using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.WorkforceScheduling.Api.Features.Scheduling;

/// <summary>
/// A branch the signed-in employee may work at, with the shift that lets them.
/// <see cref="BranchId"/> only: the names come from Identity, so no cross-service call is needed here.
/// </summary>
public sealed record MyBranchResponse(
    Guid BranchId,
    bool IsHomeBranch,
    /// The date of the next shift of the employee at this branch (null when there is none left).
    DateOnly? NextWorkDate,
    string? NextShiftName,
    TimeOnly? NextStartTime,
    TimeOnly? NextEndTime,
    /// How many coming shifts the employee has at this branch.
    int UpcomingShifts);

/// <summary>
/// BR-05 / BR-12: the branches a staff member may sign in at. The branch of the account always counts;
/// every other branch counts only while the person has a shift scheduled there, so a sign-in cannot be pointed
/// at a branch the person does not work at.
/// Route: /api/v1/workforce/my-branches.
/// </summary>
public static class MyBranchesEndpoints
{
    /// <summary>How far ahead a shift still lets the person sign in at that branch.</summary>
    public const int HorizonDays = 14;

    public static void MapMyBranchesEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/my-branches", ListAsync).RequireAuthorization(AicosPolicies.Staff);
    }

    private static async Task<List<MyBranchResponse>> ListAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, CancellationToken ct)
    {
        var userId = user.UserId ?? throw new UnauthorizedException("Bạn chưa đăng nhập.");
        var tenantId = TenantScope.Require(user);
        var today = shop.Today;
        var until = today.AddDays(HorizonDays);

        // The employee profile of the caller (null when the account has no HR profile yet).
        var me = await db.Employees.AsNoTracking()
            .FirstOrDefaultAsync(e => e.UserId == userId && e.TenantId == tenantId, ct);

        // The coming shifts of the employee: they say which branches the person may work at.
        var assignments = new List<ShiftAssignment>();
        if (me is not null)
        {
            assignments = await db.ShiftAssignments.AsNoTracking()
                .Where(a => a.EmployeeId == me.Id
                            && a.WorkDate >= today && a.WorkDate <= until
                            && ShiftAssignment.ActiveStatuses.Contains(a.Status))
                .OrderBy(a => a.WorkDate).ThenBy(a => a.StartTime)
                .ToListAsync(ct);
        }

        // The branch of the HR profile, else the branch of the token: the place the person belongs to.
        var home = me?.BranchId ?? user.BranchId;
        var branchIds = assignments.Select(a => a.BranchId).Distinct().ToList();
        if (home is { } homeId && !branchIds.Contains(homeId))
        {
            branchIds.Add(homeId);
        }

        if (branchIds.Count == 0)
        {
            return [];
        }

        var shiftIds = assignments.Where(a => a.WorkShiftId != null).Select(a => a.WorkShiftId!.Value).Distinct().ToList();
        var shiftNames = new Dictionary<Guid, string>();
        if (shiftIds.Count > 0)
        {
            shiftNames = await db.WorkShifts.AsNoTracking()
                .Where(s => shiftIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        }

        var result = new List<MyBranchResponse>();
        foreach (var branchId in branchIds)
        {
            var own = assignments.Where(a => a.BranchId == branchId).ToList();
            var next = own.FirstOrDefault();
            result.Add(new MyBranchResponse(
                branchId,
                branchId == home,
                next?.WorkDate,
                next?.WorkShiftId is { } sid ? shiftNames.GetValueOrDefault(sid, "Ca") : next is null ? null : "Ca thay",
                next?.StartTime,
                next?.EndTime,
                own.Count));
        }

        // The branch of the account first, then the other ones by their next shift.
        return result
            .OrderByDescending(b => b.IsHomeBranch)
            .ThenBy(b => b.NextWorkDate ?? DateOnly.MaxValue)
            .ToList();
    }
}
