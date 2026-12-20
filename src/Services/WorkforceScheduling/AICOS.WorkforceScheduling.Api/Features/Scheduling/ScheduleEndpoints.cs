using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Persistence;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Features.Employees;
using AICOS.WorkforceScheduling.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.WorkforceScheduling.Api.Features.Scheduling;

/// <summary><see cref="WorkDate"/> is a shop-local date "yyyy-MM-dd".</summary>
public sealed record AssignShiftRequest(Guid? EmployeeId, Guid? WorkShiftId, DateOnly? WorkDate);

public sealed record DeclineShiftRequest(string? Reason);

/// <summary>An employee registers themselves for a shift template on a date; the Branch Manager approves or rejects it.</summary>
public sealed record RegisterShiftRequest(Guid? WorkShiftId, DateOnly? WorkDate);

/// <summary>What a colleague sees of someone else's shift on the branch calendar: name and role only, nothing about attendance or pay.</summary>
public sealed record TeamShiftResponse(Guid Id, Guid? WorkShiftId, DateOnly WorkDate, string EmployeeName, string Role, AssignmentStatus Status, bool IsMine);

public sealed record RejectRegistrationRequest(string? Reason);

/// <summary>The Branch Manager moves a registered or assigned shift to another template and/or date (same employee).</summary>
public sealed record EditShiftAssignmentRequest(Guid? WorkShiftId, DateOnly? WorkDate);

public sealed record ShiftAssignmentResponse(
    Guid Id,
    Guid BranchId,
    Guid EmployeeId,
    string EmployeeName,
    Guid? WorkShiftId,
    string ShiftName,
    DateOnly WorkDate,
    TimeOnly StartTime,
    TimeOnly EndTime,
    AssignmentStatus Status,
    string? DeclineReason,
    bool IsReplacement,
    DateTime? CheckInAtUtc,
    DateTime? CheckOutAtUtc,
    AttendanceReviewStatus ReviewStatus,
    bool IsAbsent,
    DateTime? AdjustedCheckInAtUtc,
    DateTime? AdjustedCheckOutAtUtc,
    string? ReviewNote,
    double WorkedHours,
    string? ManagerStatus = null,
    string? ManagerNote = null);

/// <summary>
/// UC-28 Schedule Staff Shifts, UC-47 View Schedule. Routes: /api/v1/workforce/shift-assignments.
/// BR-48: no overlapping shifts for one employee on the same date. Only staff of the same branch are scheduled (BR-05).
/// Weekly hours are capped by <c>Workforce:MaxWeeklyHours</c> (default 48). Replacement shifts are in <c>ReplacementEndpoints</c>.
/// </summary>
public static class ScheduleEndpoints
{
    public const int MaxDaysAhead = 60;

    public static void MapScheduleEndpoints(this RouteGroupBuilder api)
    {
        var assignments = api.MapGroup("/shift-assignments").WithTags("Shift assignments");
        assignments.MapGet("/", ListAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapGet("/mine", MineAsync).RequireAuthorization(AicosPolicies.Staff);
        assignments.MapGet("/team", TeamAsync).RequireAuthorization(AicosPolicies.Staff);
        assignments.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AicosPolicies.Staff).WithName("GetShiftAssignment");
        assignments.MapPost("/", AssignAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapPut("/{id:guid}", EditAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapDelete("/{id:guid}", RemoveAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapPost("/{id:guid}/approve", ApproveRegistrationAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapPost("/{id:guid}/reject", RejectRegistrationAsync).RequireAuthorization(AicosPolicies.Management);
        assignments.MapPost("/register", RegisterAsync).RequireAuthorization(AicosPolicies.Staff);
        assignments.MapDelete("/{id:guid}/registration", WithdrawRegistrationAsync).RequireAuthorization(AicosPolicies.Staff);
        assignments.MapPost("/{id:guid}/confirm", ConfirmAsync).RequireAuthorization(AicosPolicies.Staff);
        assignments.MapPost("/{id:guid}/decline", DeclineAsync).RequireAuthorization(AicosPolicies.Staff);
    }

    // ------------------------------------------------------------------ assignments (manager)
    private static async Task<PagedResponse<ShiftAssignmentResponse>> ListAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, Guid? branchId, DateOnly? from, DateOnly? to, Guid? employeeId,
        AssignmentStatus? status, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var query = db.ShiftAssignments.AsNoTracking().Where(a => a.TenantId == tenantId);
        if (branch is not null)
        {
            query = query.Where(a => a.BranchId == branch);
        }

        if (from is not null)
        {
            query = query.Where(a => a.WorkDate >= from);
        }

        if (to is not null)
        {
            query = query.Where(a => a.WorkDate <= to);
        }

        if (employeeId is not null)
        {
            query = query.Where(a => a.EmployeeId == employeeId);
        }

        if (status is not null)
        {
            query = query.Where(a => a.Status == status);
        }

        var paged = await query.OrderBy(a => a.WorkDate).ThenBy(a => a.StartTime).ToPagedAsync(page, pageSize, a => a, ct);
        return new PagedResponse<ShiftAssignmentResponse>(await MapAsync(db, paged.Items, ct), paged.Page, paged.PageSize, paged.TotalCount);
    }

    private static async Task<IResult> AssignAsync(
        AssignShiftRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IConfiguration config, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "EmployeeId", r.EmployeeId, "Employee");
        CommonRules.RequiredId(errors, "WorkShiftId", r.WorkShiftId, "Work shift");
        ValidateDate(errors, r.WorkDate, shop);
        errors.ThrowIfAny();

        var employee = await EmployeeEndpoints.FindAsync(db, user, r.EmployeeId!.Value, ct);
        var shift = await EmployeeEndpoints.FindShiftAsync(db, user, r.WorkShiftId!.Value, ct);
        if (employee.BranchId != shift.BranchId && !CanWorkAcrossBranches(user))
        {
            throw new ValidationFailedException("WorkShiftId", "The shift belongs to a different branch than the employee.");
        }

        if (employee.Status != EmployeeStatus.Active)
        {
            throw new ValidationFailedException("EmployeeId", "The employee is inactive.");
        }

        if (!shift.IsActive)
        {
            throw new ValidationFailedException("WorkShiftId", "The shift template is inactive.");
        }

        await EnsureCanWorkAsync(db, config, employee.Id, r.WorkDate!.Value, shift.StartTime, shift.EndTime, null, ct);

        // The shift decides the branch: when a brand admin schedules somebody at another branch, the shift sits there.
        var assignment = new ShiftAssignment(employee.TenantId, shift.BranchId, employee.Id, shift, r.WorkDate!.Value);
        db.ShiftAssignments.Add(assignment);
        await db.SaveChangesAsync(ct);
        return Results.CreatedAtRoute("GetShiftAssignment", new { id = assignment.Id }, (await MapAsync(db, [assignment], ct))[0]);
    }

    /// <summary>Approve a registration: re-checks overlap and weekly hours, because other shifts may have been added since.</summary>
    private static async Task<ShiftAssignmentResponse> ApproveRegistrationAsync(
        Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IConfiguration config, CancellationToken ct)
    {
        var assignment = await FindAsync(db, user, id, ct);
        if (assignment.Status != AssignmentStatus.Requested)
        {
            throw new BusinessRuleException("shift.invalid_status", $"A shift in status {assignment.Status} cannot be approved.");
        }

        EnsureNotOver(assignment.WorkDate, assignment.EndTime, shop);
        await EnsureCanWorkAsync(db, config, assignment.EmployeeId, assignment.WorkDate, assignment.StartTime, assignment.EndTime, assignment.Id, ct);
        assignment.ApproveRegistration();
        await db.SaveChangesAsync(ct);
        return (await MapAsync(db, [assignment], ct))[0];
    }

    private static async Task<ShiftAssignmentResponse> RejectRegistrationAsync(
        Guid id, RejectRegistrationRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.MaxLength(errors, "Reason", r.Reason, "Reason", 500);
        errors.ThrowIfAny();

        var assignment = await FindAsync(db, user, id, ct);
        assignment.RejectRegistration(r.Reason);
        await db.SaveChangesAsync(ct);
        return (await MapAsync(db, [assignment], ct))[0];
    }

    /// <summary>The manager changes the shift template and/or date of an existing assignment or registration.</summary>
    private static async Task<ShiftAssignmentResponse> EditAsync(
        Guid id, EditShiftAssignmentRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IConfiguration config, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "WorkShiftId", r.WorkShiftId, "Work shift");
        ValidateDate(errors, r.WorkDate, shop);
        errors.ThrowIfAny();

        var assignment = await FindAsync(db, user, id, ct);
        var employee = await EmployeeEndpoints.FindAsync(db, user, assignment.EmployeeId, ct);
        var shift = await EmployeeEndpoints.FindShiftAsync(db, user, r.WorkShiftId!.Value, ct);
        if (employee.BranchId != shift.BranchId && !CanWorkAcrossBranches(user))
        {
            throw new ValidationFailedException("WorkShiftId", "The shift belongs to a different branch than the employee.");
        }

        if (!shift.IsActive)
        {
            throw new ValidationFailedException("WorkShiftId", "The shift template is inactive.");
        }

        var counts = ShiftAssignment.ActiveStatuses.Contains(assignment.Status) || assignment.Status == AssignmentStatus.Requested;
        if (counts)
        {
            await EnsureCanWorkAsync(db, config, assignment.EmployeeId, r.WorkDate!.Value, shift.StartTime, shift.EndTime, assignment.Id, ct);
        }

        assignment.Reschedule(shift, r.WorkDate!.Value);
        await db.SaveChangesAsync(ct);
        return (await MapAsync(db, [assignment], ct))[0];
    }

    private static void ValidateDate(ValidationErrors errors, DateOnly? workDate, ShopClock shop)
    {
        if (workDate is null)
        {
            errors.Add("WorkDate", "Work date is required (yyyy-MM-dd).");
        }
        else if (workDate < shop.Today)
        {
            errors.Add("WorkDate", "Cannot schedule a shift in the past.");
        }
        else if (workDate > shop.Today.AddDays(MaxDaysAhead))
        {
            errors.Add("WorkDate", $"Shifts can be scheduled at most {MaxDaysAhead} days ahead.");
        }
    }

    private static void EnsureNotOver(DateOnly workDate, TimeOnly endTime, ShopClock shop)
    {
        if (shop.ToUtc(workDate, endTime) <= shop.UtcNow)
        {
            throw new BusinessRuleException("shift.over", "That shift is already over.");
        }
    }

    private static async Task<IResult> RemoveAsync(Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, CancellationToken ct)
    {
        var assignment = await FindAsync(db, user, id, ct);
        if (assignment.CheckInAtUtc is not null || assignment.ReviewStatus == AttendanceReviewStatus.Approved)
        {
            throw new ConflictException("The employee already worked or was reviewed for this shift; it cannot be removed.", "shift.already_started");
        }

        var replacements = await db.ReplacementShifts
            .Where(r => (r.OriginalAssignmentId == id || r.ApprovedAssignmentId == id) && r.Status != ReplacementStatus.Cancelled).ToListAsync(ct);
        if (replacements.Any(r => r.Status != ReplacementStatus.Open))
        {
            throw new ConflictException("A replacement was already approved for this shift; it cannot be removed.", "shift.has_replacement");
        }

        // Taking the person off the shift ends the search for somebody to take it: the open request is cancelled with its sign-ups.
        foreach (var open in replacements)
        {
            open.Cancel("The shift was removed from the schedule.", user.UserId, shop.UtcNow);
            foreach (var pending in await db.ReplacementApplications.Where(a => a.ReplacementShiftId == open.Id && a.Status == ApplicationStatus.Pending).ToListAsync(ct))
            {
                pending.Reject();
            }
        }

        db.ShiftAssignments.Remove(assignment);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ assignments (employee)
    private static async Task<List<ShiftAssignmentResponse>> MineAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        var start = from ?? shop.Today;
        var end = to ?? start.AddDays(13);
        var items = await db.ShiftAssignments.AsNoTracking()
            .Where(a => a.EmployeeId == me.Id && a.WorkDate >= start && a.WorkDate <= end)
            .OrderBy(a => a.WorkDate).ThenBy(a => a.StartTime)
            .ToListAsync(ct);
        return await MapAsync(db, items, ct);
    }

    /// <summary>The calendar of the employee's own branch: who registered for or works each shift (pending and approved), so a free or full shift is visible before registering.</summary>
    private static async Task<List<TeamShiftResponse>> TeamAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        var start = from ?? shop.Today;
        var end = to ?? start.AddDays(6);
        if (end < start || end > start.AddDays(31))
        {
            end = start.AddDays(6);
        }

        var visible = new[] { AssignmentStatus.Requested, AssignmentStatus.Assigned, AssignmentStatus.Confirmed };
        return await (from a in db.ShiftAssignments.AsNoTracking()
                      join e in db.Employees.AsNoTracking() on a.EmployeeId equals e.Id
                      where a.BranchId == me.BranchId && a.WorkDate >= start && a.WorkDate <= end && visible.Contains(a.Status)
                      orderby a.WorkDate, a.StartTime
                      select new TeamShiftResponse(a.Id, a.WorkShiftId, a.WorkDate, e.FullName, e.Role, a.Status, a.EmployeeId == me.Id)).ToListAsync(ct);
    }

    /// <summary>
    /// The employee registers for a shift of their own branch. Nothing is scheduled until the Branch Manager approves it,
    /// so the manager no longer has to add every shift by hand.
    /// </summary>
    private static async Task<IResult> RegisterAsync(
        RegisterShiftRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IConfiguration config, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "WorkShiftId", r.WorkShiftId, "Work shift");
        ValidateDate(errors, r.WorkDate, shop);
        errors.ThrowIfAny();

        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        if (me.Status != EmployeeStatus.Active)
        {
            throw new ValidationFailedException("EmployeeId", "The employee is inactive.");
        }

        // Full-time staff have a fixed schedule the manager makes (they confirm it or ask to swap); only part-time staff sign up for shifts.
        if (me.ContractType == ContractType.FullTime && !me.IsManager)
        {
            throw new BusinessRuleException(
                "shift.fulltime_scheduled_by_manager",
                "Full-time staff are scheduled by their manager and do not sign up for shifts.");
        }

        var tenantId = TenantScope.Require(user);
        var shift = await db.WorkShifts.FirstOrDefaultAsync(s => s.Id == r.WorkShiftId && s.TenantId == tenantId && s.DeletedAtUtc == null, ct)
            ?? throw new NotFoundException("Work shift", r.WorkShiftId!.Value);
        if (shift.BranchId != me.BranchId)
        {
            throw new NotFoundException("Work shift", shift.Id); // staff only register for the shifts of their own branch
        }

        if (!shift.IsActive)
        {
            throw new ValidationFailedException("WorkShiftId", "The shift template is inactive.");
        }

        EnsureNotOver(r.WorkDate!.Value, shift.EndTime, shop);
        await EnsureCanWorkAsync(db, config, me.Id, r.WorkDate!.Value, shift.StartTime, shift.EndTime, null, ct);

        var assignment = ShiftAssignment.Register(me.TenantId, shift.BranchId, me.Id, shift, r.WorkDate!.Value);
        db.ShiftAssignments.Add(assignment);
        await db.SaveChangesAsync(ct);
        return Results.CreatedAtRoute("GetShiftAssignment", new { id = assignment.Id }, (await MapAsync(db, [assignment], ct))[0]);
    }

    /// <summary>The employee takes back a registration the manager has not decided yet.</summary>
    private static async Task<IResult> WithdrawRegistrationAsync(Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var assignment = await FindOwnAsync(db, user, id, ct);
        if (assignment.Status != AssignmentStatus.Requested)
        {
            throw new BusinessRuleException("shift.invalid_status", "Only a registration that is still waiting for approval can be withdrawn.");
        }

        db.ShiftAssignments.Remove(assignment);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<ShiftAssignmentResponse> GetAsync(Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var assignment = await db.ShiftAssignments.FirstOrDefaultAsync(a => a.Id == id && a.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Shift assignment", id);

        if (user.IsInRole(AicosRoles.BrandAdmin) || user.IsInRole(AicosRoles.BranchManager))
        {
            BranchAccess.EnsureCanAccess(user, assignment.BranchId);
        }
        else if (assignment.EmployeeId != (await EmployeeLookup.CurrentAsync(db, user, ct)).Id)
        {
            throw new NotFoundException("Shift assignment", id); // other people shifts are not visible to staff
        }

        return (await MapAsync(db, [assignment], ct))[0];
    }

    private static async Task<ShiftAssignmentResponse> ConfirmAsync(Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var assignment = await FindOwnAsync(db, user, id, ct);
        assignment.Confirm();
        await db.SaveChangesAsync(ct);
        return (await MapAsync(db, [assignment], ct))[0];
    }

    /// <summary>The employee cannot work this shift; the manager sees it as Declined and can open a replacement shift for it (UC-30).</summary>
    private static async Task<ShiftAssignmentResponse> DeclineAsync(
        Guid id, DeclineShiftRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, "Reason", r.Reason, "Reason", 500);
        errors.ThrowIfAny();

        var assignment = await FindOwnAsync(db, user, id, ct);
        assignment.Decline(r.Reason!);
        await db.SaveChangesAsync(ct);
        return (await MapAsync(db, [assignment], ct))[0];
    }

    // ------------------------------------------------------------------ rules and helpers
    /// <summary>
    /// BR-05 / BR-12: only a manager of the brand may schedule somebody at another branch (the shift then
    /// lets the person sign in at that branch). A branch manager stays inside their own branch.
    /// </summary>
    private static bool CanWorkAcrossBranches(ICurrentUser user) => user.IsInRole(AicosRoles.BrandAdmin);

    /// <summary>BR-48 (no overlap on the same date) + weekly hour cap. Replaced and declined shifts do not count.</summary>
    internal static async Task EnsureCanWorkAsync(
        WorkforceSchedulingDbContext db, IConfiguration config, Guid employeeId, DateOnly date, TimeOnly start, TimeOnly end,
        Guid? excludeAssignmentId, CancellationToken ct)
    {
        var weekStart = date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); // Monday
        var weekEnd = weekStart.AddDays(6);
        var week = await db.ShiftAssignments.AsNoTracking()
            .Where(a => a.EmployeeId == employeeId && a.Id != excludeAssignmentId && a.WorkDate >= weekStart && a.WorkDate <= weekEnd
                        && (ShiftAssignment.ActiveStatuses.Contains(a.Status) || a.Status == AssignmentStatus.Requested))
            .ToListAsync(ct);

        if (week.Any(a => a.WorkDate == date && a.Overlaps(start, end)))
        {
            throw new ConflictException("BR-48: the employee already has a shift overlapping this time on that date.", "shift.overlap");
        }

        var maxHours = config.GetValue("Workforce:MaxWeeklyHours", 48);
        var hours = week.Sum(a => a.Hours) + (end - start).TotalHours;
        if (hours > maxHours)
        {
            throw new BusinessRuleException("shift.weekly_hours_exceeded", $"This would give the employee {hours:0.#} hours that week (max {maxHours}).");
        }
    }

    /// <summary>Another brand assignment is not found (BR-04); one of another branch is forbidden for branch staff (BR-05).</summary>
    internal static async Task<ShiftAssignment> FindAsync(WorkforceSchedulingDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var assignment = await db.ShiftAssignments.FirstOrDefaultAsync(a => a.Id == id && a.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Shift assignment", id);
        BranchAccess.EnsureCanAccess(user, assignment.BranchId);
        return assignment;
    }

    /// <summary>The caller must be the employee the shift is assigned to (BR-49: nobody acts for someone else).</summary>
    internal static async Task<ShiftAssignment> FindOwnAsync(WorkforceSchedulingDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        return await db.ShiftAssignments.FirstOrDefaultAsync(a => a.Id == id && a.EmployeeId == me.Id, ct)
            ?? throw new NotFoundException("Shift assignment", id);
    }

    internal static async Task<List<ShiftAssignmentResponse>> MapAsync(WorkforceSchedulingDbContext db, IReadOnlyList<ShiftAssignment> items, CancellationToken ct)
    {
        var employeeIds = items.Select(a => a.EmployeeId).Distinct().ToList();
        var shiftIds = items.Where(a => a.WorkShiftId != null).Select(a => a.WorkShiftId!.Value).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => employeeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        var shifts = await db.WorkShifts.AsNoTracking().Where(s => shiftIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        return items.Select(a => new ShiftAssignmentResponse(
            a.Id, a.BranchId, a.EmployeeId, names.GetValueOrDefault(a.EmployeeId, string.Empty), a.WorkShiftId,
            a.WorkShiftId is { } sid ? shifts.GetValueOrDefault(sid, "Shift") : "Replacement shift",
            a.WorkDate, a.StartTime, a.EndTime, a.Status, a.DeclineReason, a.IsReplacement, a.CheckInAtUtc, a.CheckOutAtUtc, a.ReviewStatus, a.IsAbsent,
            a.AdjustedCheckInAtUtc, a.AdjustedCheckOutAtUtc, a.ReviewNote, a.WorkedHours, a.ManagerStatus, a.ManagerNote)).ToList();
    }
}
