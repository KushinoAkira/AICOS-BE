using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Features.Employees;
using AICOS.WorkforceScheduling.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.WorkforceScheduling.Api.Features.Scheduling;

public sealed record CreateStaffSupportRequest(Guid? WorkShiftId, DateOnly? WorkDate, int? Headcount, string? Reason, string? Role);

public sealed record AssignStaffSupportRequest(Guid? EmployeeId);

public sealed record StaffSupportAssignmentResponse(
    Guid Id,
    Guid OfferingBranchId,
    string OfferingBranchName,
    Guid EmployeeId,
    string EmployeeName,
    string Role,
    Guid? ShiftAssignmentId,
    StaffSupportAssignmentStatus Status);

public sealed record StaffSupportRequestResponse(
    Guid Id,
    Guid BranchId,
    string BranchName,
    DateOnly WorkDate,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string ShiftName,
    Guid WorkShiftId,
    int Headcount,
    int FilledCount,
    string Reason,
    string? Role,
    StaffSupportStatus Status,
    DateTime CreatedAtUtc,
    IReadOnlyList<StaffSupportAssignmentResponse> Assignments);

/// <summary>
/// Peak-time help across branches. The manager who is short of people opens a request. A manager of another branch
/// accepts it by putting one of their own Barista or Cashier on the shift. The assignment's branch is the branch that
/// asked, so that person can sign in there. This is not a same-branch replacement shift.
/// Routes: /api/v1/workforce/staff-support-requests.
/// </summary>
public static class StaffSupportEndpoints
{
    private static readonly string[] StaffRoles = [AicosRoles.Barista, AicosRoles.Cashier];

    public static void MapStaffSupportEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/staff-support-requests").WithTags("Staff support");
        group.MapGet("/", ListAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapPost("/", CreateAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapPost("/{id:guid}/assign", AssignAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapPost("/{id:guid}/assignments/{assignmentId:guid}/withdraw", WithdrawAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapPost("/{id:guid}/cancel", CancelAsync).RequireAuthorization(AicosPolicies.Management);
    }

    private static async Task<List<StaffSupportRequestResponse>> ListAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory branches, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var query = db.StaffSupportRequests.AsNoTracking().Where(r => r.TenantId == tenantId);
        if (!user.IsInRole(AicosRoles.BrandAdmin))
        {
            var own = user.BranchId ?? throw new ForbiddenException("Tài khoản của bạn chưa được gán chi nhánh.");
            var helped = db.StaffSupportAssignments.Where(a => a.OfferingBranchId == own).Select(a => a.RequestId);
            query = query.Where(r => r.BranchId == own || r.Status == StaffSupportStatus.Open || helped.Contains(r.Id));
        }

        var items = await query.OrderByDescending(r => r.WorkDate).ThenByDescending(r => r.CreatedAtUtc).ToListAsync(ct);
        return await MapAsync(db, branches, items, ct);
    }

    private static async Task<IResult> CreateAsync(
        CreateStaffSupportRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory branches, ShopClock shop, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "WorkShiftId", r.WorkShiftId, "Work shift");
        CommonRules.Required(errors, "Reason", r.Reason, "Reason", StaffSupportRequest.ReasonMaxLength);
        if (r.WorkDate is null)
        {
            errors.Add("WorkDate", "Work date is required (yyyy-MM-dd).");
        }
        else if (r.WorkDate < shop.Today)
        {
            errors.Add("WorkDate", "Cannot ask for help on a past date.");
        }
        else if (r.WorkDate > shop.Today.AddDays(ScheduleEndpoints.MaxDaysAhead))
        {
            errors.Add("WorkDate", $"Help can be requested at most {ScheduleEndpoints.MaxDaysAhead} days ahead.");
        }

        if (r.Headcount is null or < 1 or > StaffSupportRequest.MaxHeadcount)
        {
            errors.Add("Headcount", $"Ask for between 1 and {StaffSupportRequest.MaxHeadcount} people.");
        }

        var role = StaffRoles.FirstOrDefault(x => string.Equals(x, r.Role?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (role is null)
        {
            errors.Add("Role", "Say which role you need: Barista or Cashier.");
        }

        errors.ThrowIfAny();

        var shift = await EmployeeEndpoints.FindShiftAsync(db, user, r.WorkShiftId!.Value, ct);
        if (!shift.IsActive || shift.DeletedAtUtc is not null)
        {
            throw new ValidationFailedException("WorkShiftId", "The shift template is inactive.");
        }

        if (shop.ToUtc(r.WorkDate!.Value, shift.EndTime) <= shop.UtcNow)
        {
            throw new BusinessRuleException("support.shift_over", "That shift is already over.");
        }

        await BranchScope.EnsureUsableAsync(branches, shift.BranchId, requireActive: true, ct);
        var request = new StaffSupportRequest(shift.TenantId, shift.BranchId, shift, r.WorkDate!.Value, r.Headcount!.Value, r.Reason!, role!);
        db.StaffSupportRequests.Add(request);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/workforce/staff-support-requests/{request.Id}", (await MapAsync(db, branches, [request], ct))[0]);
    }

    /// <summary>A manager of another branch accepts the request by scheduling one of their own staff onto it.</summary>
    private static async Task<StaffSupportRequestResponse> AssignAsync(
        Guid id, AssignStaffSupportRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory branches, IConfiguration config, ShopClock shop, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "EmployeeId", r.EmployeeId, "Employee");
        errors.ThrowIfAny();

        var request = await FindVisibleAsync(db, user, id, ct);
        if (shop.ToUtc(request.WorkDate, request.EndTime) <= shop.UtcNow)
        {
            throw new BusinessRuleException("support.shift_over", "That shift is already over.");
        }

        var employee = await db.Employees.FirstOrDefaultAsync(e => e.Id == r.EmployeeId && e.TenantId == request.TenantId, ct)
            ?? throw new NotFoundException("Employee", r.EmployeeId!);
        if (employee.BranchId == request.BranchId)
        {
            throw new BusinessRuleException("support.same_branch", "Send somebody from another branch. People of this branch are scheduled on the normal roster.");
        }

        if (!user.IsInRole(AicosRoles.BrandAdmin) && employee.BranchId != user.BranchId)
        {
            throw new ForbiddenException("You can only send staff of your own branch.", "branch.forbidden");
        }

        if (!StaffRoles.Contains(employee.Role))
        {
            throw new BusinessRuleException("support.not_staff", "Only a barista or a cashier can be sent to another branch.");
        }

        if (request.Role is not null && !string.Equals(employee.Role, request.Role, StringComparison.Ordinal))
        {
            throw new BusinessRuleException("support.role_mismatch", $"This request needs a {request.Role}, but {employee.FullName} is a {employee.Role}.");
        }

        if (employee.Status != EmployeeStatus.Active)
        {
            throw new BusinessRuleException("support.employee_inactive", "The employee is inactive.");
        }

        if (await db.StaffSupportAssignments.AnyAsync(a => a.RequestId == request.Id && a.EmployeeId == employee.Id && a.Status == StaffSupportAssignmentStatus.Assigned, ct))
        {
            throw new ConflictException("This employee is already assigned to the request.", "support.duplicate");
        }

        var shift = await db.WorkShifts.FirstOrDefaultAsync(s => s.Id == request.WorkShiftId && s.TenantId == request.TenantId, ct)
            ?? throw new NotFoundException("Work shift", request.WorkShiftId);
        if (!shift.IsActive || shift.DeletedAtUtc is not null)
        {
            throw new BusinessRuleException("support.shift_inactive", "The shift template is inactive.");
        }

        // Two managers can click within the same second. Lock the request row so the second one
        // counts the seats the first one already took, instead of both reading "still open".
        return await InTransactionAsync(db, ct, async tx =>
        {
        await LockRequestAsync(db, request.Id, ct);
        await db.Entry(request).ReloadAsync(ct);
        if (request.Status != StaffSupportStatus.Open)
        {
            throw new BusinessRuleException("support.not_open", $"A request in status {request.Status} no longer takes people.");
        }

        var filled = await db.StaffSupportAssignments.CountAsync(a => a.RequestId == request.Id && a.Status == StaffSupportAssignmentStatus.Assigned, ct);
        if (filled >= request.Headcount)
        {
            request.MarkFilled();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            throw new BusinessRuleException("support.filled", "This request already has enough people.");
        }

        await ScheduleEndpoints.EnsureCanWorkAsync(db, config, employee.Id, request.WorkDate, shift.StartTime, shift.EndTime, null, ct);

        var assignment = new ShiftAssignment(request.TenantId, request.BranchId, employee.Id, shift, request.WorkDate);
        db.ShiftAssignments.Add(assignment);
        db.StaffSupportAssignments.Add(new StaffSupportAssignment(request.Id, employee.BranchId, employee.Id, assignment.Id, user.UserId));
        if (filled + 1 >= request.Headcount)
        {
            request.MarkFilled();
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await MapAsync(db, branches, [request], ct))[0];
        });
    }

    private static async Task<StaffSupportRequestResponse> WithdrawAsync(
        Guid id, Guid assignmentId, WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory branches, CancellationToken ct)
    {
        var request = await FindVisibleAsync(db, user, id, ct);
        return await InTransactionAsync(db, ct, async tx =>
        {
        await LockRequestAsync(db, request.Id, ct);
        await db.Entry(request).ReloadAsync(ct);
        if (request.Status == StaffSupportStatus.Cancelled)
        {
            throw new BusinessRuleException("support.not_open", "This request is cancelled.");
        }

        var link = await db.StaffSupportAssignments.FirstOrDefaultAsync(a => a.Id == assignmentId && a.RequestId == request.Id, ct)
            ?? throw new NotFoundException("Staff support assignment", assignmentId);
        if (!user.IsInRole(AicosRoles.BrandAdmin) && link.OfferingBranchId != user.BranchId && request.BranchId != user.BranchId)
        {
            throw new ForbiddenException("You can only take back staff you sent, or staff sent to your branch.", "branch.forbidden");
        }

        await RemoveLinkAsync(db, link, ct);
        request.Reopen();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await MapAsync(db, branches, [request], ct))[0];
        });
    }

    private static async Task<StaffSupportRequestResponse> CancelAsync(
        Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory branches, CancellationToken ct)
    {
        var request = await FindVisibleAsync(db, user, id, ct);
        if (!user.IsInRole(AicosRoles.BrandAdmin) && request.BranchId != user.BranchId)
        {
            throw new ForbiddenException("Only the branch that asked can cancel the request.", "branch.forbidden");
        }

        return await InTransactionAsync(db, ct, async tx =>
        {
        await LockRequestAsync(db, request.Id, ct);
        await db.Entry(request).ReloadAsync(ct);
        if (request.Status == StaffSupportStatus.Cancelled)
        {
            throw new BusinessRuleException("support.not_open", "This request is already cancelled.");
        }

        var links = await db.StaffSupportAssignments.Where(a => a.RequestId == request.Id && a.Status == StaffSupportAssignmentStatus.Assigned).ToListAsync(ct);
        foreach (var link in links)
        {
            await RemoveLinkAsync(db, link, ct);
        }

        request.Cancel();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await MapAsync(db, branches, [request], ct))[0];
        });
    }

    /// <summary>Runs the work as one retriable unit: the DbContext uses a retrying execution strategy, which rejects a bare BeginTransaction.</summary>
    private static Task<T> InTransactionAsync<T>(WorkforceSchedulingDbContext db, CancellationToken ct, Func<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction, Task<T>> work)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            return await work(tx);
        });

    /// <summary>Hold the request row until this transaction commits, so two assigns cannot both pass the headcount check.</summary>
    private static async Task LockRequestAsync(WorkforceSchedulingDbContext db, Guid id, CancellationToken ct)
    {
        await db.StaffSupportRequests
            .FromSqlInterpolated($"SELECT * FROM workforce.staff_support_requests WHERE id = {id} FOR UPDATE")
            .AsTracking()
            .ToListAsync(ct);
    }

    private static async Task RemoveLinkAsync(WorkforceSchedulingDbContext db, StaffSupportAssignment link, CancellationToken ct)
    {
        if (link.ShiftAssignmentId is { } shiftId)
        {
            var shift = await db.ShiftAssignments.FirstOrDefaultAsync(a => a.Id == shiftId, ct);
            if (shift is not null)
            {
                if (shift.CheckInAtUtc is not null || shift.ReviewStatus == AttendanceReviewStatus.Approved)
                {
                    throw new ConflictException("The employee already worked this shift; it cannot be removed.", "shift.already_started");
                }

                link.Withdraw();
                db.ShiftAssignments.Remove(shift);
                return;
            }
        }

        if (link.Status == StaffSupportAssignmentStatus.Assigned)
        {
            link.Withdraw();
        }
    }

    private static async Task<StaffSupportRequest> FindVisibleAsync(WorkforceSchedulingDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var request = await db.StaffSupportRequests.FirstOrDefaultAsync(r => r.Id == id && r.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Staff support request", id);
        if (user.IsInRole(AicosRoles.BrandAdmin) || request.BranchId == user.BranchId || request.Status == StaffSupportStatus.Open)
        {
            return request;
        }

        var helped = await db.StaffSupportAssignments.AnyAsync(a => a.RequestId == request.Id && a.OfferingBranchId == user.BranchId, ct);
        if (!helped)
        {
            throw new NotFoundException("Staff support request", id);
        }

        return request;
    }

    private static async Task<List<StaffSupportRequestResponse>> MapAsync(
        WorkforceSchedulingDbContext db, IBranchDirectory branches, IReadOnlyList<StaffSupportRequest> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var ids = items.Select(r => r.Id).ToList();
        var links = await db.StaffSupportAssignments.AsNoTracking().Where(a => ids.Contains(a.RequestId)).ToListAsync(ct);
        var employeeIds = links.Select(a => a.EmployeeId).Distinct().ToList();
        var employees = await db.Employees.AsNoTracking().Where(e => employeeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var branchIds = items.Select(r => r.BranchId).Concat(links.Select(a => a.OfferingBranchId)).Distinct().ToList();
        var names = new Dictionary<Guid, string>();
        foreach (var branchId in branchIds)
        {
            names[branchId] = await BranchNameAsync(branches, branchId, ct);
        }

        return items.Select(r =>
        {
            var mine = links.Where(a => a.RequestId == r.Id).OrderBy(a => a.CreatedAtUtc).ToList();
            var filled = mine.Count(a => a.Status == StaffSupportAssignmentStatus.Assigned);
            return new StaffSupportRequestResponse(
                r.Id, r.BranchId, names.GetValueOrDefault(r.BranchId) ?? "", r.WorkDate, r.StartTime, r.EndTime, r.ShiftName, r.WorkShiftId,
                r.Headcount, filled, r.Reason, r.Role, r.Status, r.CreatedAtUtc,
                mine.Select(a =>
                {
                    employees.TryGetValue(a.EmployeeId, out var employee);
                    return new StaffSupportAssignmentResponse(
                        a.Id, a.OfferingBranchId, names.GetValueOrDefault(a.OfferingBranchId) ?? "", a.EmployeeId,
                        employee?.FullName ?? "", employee?.Role ?? "", a.ShiftAssignmentId, a.Status);
                }).ToList());
        }).ToList();
    }

    /// <summary>A branch manager may read only their own branch in Identity. The screen fills the other names from the public branch list.</summary>
    private static async Task<string> BranchNameAsync(IBranchDirectory branches, Guid branchId, CancellationToken ct)
    {
        try
        {
            return (await branches.GetAsync(branchId, ct)).Name;
        }
        catch (ForbiddenException)
        {
            return "";
        }
    }
}
