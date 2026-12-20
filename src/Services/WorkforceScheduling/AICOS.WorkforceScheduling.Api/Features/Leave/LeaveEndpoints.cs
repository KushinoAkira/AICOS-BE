using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Messaging;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Features.Payroll;
using AICOS.WorkforceScheduling.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.WorkforceScheduling.Api.Features.Leave;

/// <summary>POST /leave-requests: a full-time employee asks the branch manager for a whole day off.</summary>
public sealed record LeaveRequestBody(DateOnly? Date, string? Reason);

/// <summary>Body of approve / reject. A reason is required when rejecting.</summary>
public sealed record LeaveReviewBody(string? Note);

public sealed record LeaveRequestResponse(
    Guid Id, Guid EmployeeId, string EmployeeName, Guid BranchId, DateOnly Date, string Reason, string Status, string? ReviewNote, DateTime? ReviewedAtUtc, DateTime CreatedAtUtc)
{
    public static LeaveRequestResponse From(LeaveRequest l, string employeeName) =>
        new(l.Id, l.EmployeeId, employeeName, l.BranchId, l.Date, l.Reason, l.Status.ToString(), l.ReviewNote, l.ReviewedAtUtc, l.CreatedAtUtc);
}

/// <summary>
/// Full-time employees do not sign up for shifts, so a day off is a request the branch manager answers. Routes:
/// /api/v1/workforce/leave-requests. Staff: create, list their own, withdraw a waiting one. Branch manager: list, approve, reject.
/// Approving turns the day into a paid leave day (BR-53: full-time staff are paid per working day) and releases the employee's shifts that day.
/// </summary>
public static class LeaveEndpoints
{
    public const int MaxDaysAhead = 90;

    public static void MapLeaveEndpoints(this RouteGroupBuilder api)
    {
        var leave = api.MapGroup("/leave-requests").WithTags("Leave requests");
        leave.MapPost("/", CreateAsync).RequireAuthorization(AicosPolicies.Staff);
        leave.MapGet("/mine", MineAsync).RequireAuthorization(AicosPolicies.Staff);
        leave.MapDelete("/{id:guid}", WithdrawAsync).RequireAuthorization(AicosPolicies.Staff);
        leave.MapGet("/", ListAsync).RequireAuthorization(AicosPolicies.Management);
        leave.MapPost("/{id:guid}/approve", ApproveAsync).RequireAuthorization(AicosPolicies.Management);
        leave.MapPost("/{id:guid}/reject", RejectAsync).RequireAuthorization(AicosPolicies.Management);
    }

    private static async Task<IResult> CreateAsync(
        LeaveRequestBody r, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, "Reason", r.Reason, "Reason", LeaveRequest.ReasonMaxLength);
        if (r.Date is null)
        {
            errors.Add("Date", "Date is required (yyyy-MM-dd).");
        }
        else if (r.Date < shop.Today)
        {
            errors.Add("Date", "A day off cannot be asked for a day that has already passed.");
        }
        else if (r.Date > shop.Today.AddDays(MaxDaysAhead))
        {
            errors.Add("Date", $"A day off can be asked at most {MaxDaysAhead} days ahead.");
        }

        errors.ThrowIfAny();

        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        if (me.Status != EmployeeStatus.Active)
        {
            throw new ValidationFailedException("EmployeeId", "The employee is inactive.");
        }

        if (me.IsManager || me.ContractType != ContractType.FullTime)
        {
            throw new BusinessRuleException(
                "leave.full_time_only",
                "Day-off requests are for full-time staff. Part-time staff simply do not sign up for the shifts they cannot work.");
        }

        var date = r.Date!.Value;
        await PayrollLock.EnsureOpenAsync(db, me.TenantId, me.BranchId, date, ct);
        if (await db.PaidLeaveDays.AnyAsync(d => d.EmployeeId == me.Id && d.Date == date, ct)
            || await db.LeaveRequests.AnyAsync(l => l.EmployeeId == me.Id && l.Date == date && l.Status == LeaveRequestStatus.Pending, ct))
        {
            throw new ConflictException("There is already a day-off request or a paid leave day on that date.", "leave.duplicate");
        }

        var request = new LeaveRequest(me.TenantId, me.BranchId, me.Id, date, r.Reason!.Trim());
        db.LeaveRequests.Add(request);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/workforce/leave-requests/{request.Id}", LeaveRequestResponse.From(request, me.FullName));
    }

    private static async Task<List<LeaveRequestResponse>> MineAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        var start = from ?? shop.Today.AddDays(-30);
        var end = to ?? shop.Today.AddDays(MaxDaysAhead);
        var rows = await db.LeaveRequests.AsNoTracking()
            .Where(l => l.EmployeeId == me.Id && l.Date >= start && l.Date <= end)
            .OrderBy(l => l.Date).ThenBy(l => l.CreatedAtUtc)
            .ToListAsync(ct);
        return rows.Select(l => LeaveRequestResponse.From(l, me.FullName)).ToList();
    }

    private static async Task<IResult> WithdrawAsync(Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var me = await EmployeeLookup.CurrentAsync(db, user, ct);
        var request = await db.LeaveRequests.FirstOrDefaultAsync(l => l.Id == id && l.EmployeeId == me.Id, ct)
            ?? throw new NotFoundException("Leave request", id);
        request.Withdraw();
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<List<LeaveRequestResponse>> ListAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, Guid? branchId, LeaveRequestStatus? status, DateOnly? from, DateOnly? to,
        CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var query = db.LeaveRequests.AsNoTracking().Where(l => l.TenantId == tenantId);
        if (branch is not null)
        {
            query = query.Where(l => l.BranchId == branch);
        }

        if (status is not null)
        {
            query = query.Where(l => l.Status == status);
        }

        if (from is not null)
        {
            query = query.Where(l => l.Date >= from);
        }

        if (to is not null)
        {
            query = query.Where(l => l.Date <= to);
        }

        var rows = await query.OrderBy(l => l.Date).ThenBy(l => l.CreatedAtUtc).Take(500).ToListAsync(ct);
        var ids = rows.Select(l => l.EmployeeId).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        return rows.Select(l => LeaveRequestResponse.From(l, names.GetValueOrDefault(l.EmployeeId, "?"))).ToList();
    }

    private static async Task<LeaveRequestResponse> ApproveAsync(
        Guid id, LeaveReviewBody? body, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var request = await FindAsync(db, user, id, ct);
        PayrollPeriodEndpoints.EnsureManagerPaysStaff(user);
        var employee = await db.Employees.AsNoTracking().FirstAsync(e => e.Id == request.EmployeeId, ct);
        if (employee.ContractType != ContractType.FullTime)
        {
            throw new BusinessRuleException("payroll.paid_leave_full_time_only", "Paid leave days are for full-time employees only.");
        }

        await PayrollLock.EnsureOpenAsync(db, request.TenantId, request.BranchId, request.Date, ct);
        request.Approve(user.UserId, body?.Note, shop.UtcNow);

        if (!await db.PaidLeaveDays.AnyAsync(d => d.EmployeeId == request.EmployeeId && d.Date == request.Date, ct))
        {
            db.PaidLeaveDays.Add(new PaidLeaveDay(request.TenantId, request.BranchId, request.EmployeeId, request.Date, request.Reason));
        }

        // The employee is off that day: release the shifts the manager gave them (one that was already started stays).
        var shifts = await db.ShiftAssignments
            .Where(a => a.EmployeeId == request.EmployeeId && a.WorkDate == request.Date && a.CheckInAtUtc == null
                        && (a.Status == AssignmentStatus.Assigned || a.Status == AssignmentStatus.Confirmed))
            .ToListAsync(ct);
        foreach (var shift in shifts)
        {
            shift.Decline("Nghỉ phép đã được duyệt.");
        }

        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(
            bus, user, loggers.CreateLogger("AICOS.Workforce.Leave"), request.TenantId, "leave.approved", "LeaveRequest", request.Id, null,
            new { request.EmployeeId, request.BranchId, request.Date, ReleasedShifts = shifts.Count });
        return LeaveRequestResponse.From(request, employee.FullName);
    }

    private static async Task<LeaveRequestResponse> RejectAsync(
        Guid id, LeaveReviewBody? body, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.Required(errors, "Note", body?.Note, "Reason", LeaveRequest.ReasonMaxLength);
        errors.ThrowIfAny();

        var request = await FindAsync(db, user, id, ct);
        request.Reject(user.UserId, body!.Note!, shop.UtcNow);
        await db.SaveChangesAsync(ct);
        var name = await db.Employees.AsNoTracking().Where(e => e.Id == request.EmployeeId).Select(e => e.FullName).FirstAsync(ct);
        await AuditTrail.PublishAsync(
            bus, user, loggers.CreateLogger("AICOS.Workforce.Leave"), request.TenantId, "leave.rejected", "LeaveRequest", request.Id, null,
            new { request.EmployeeId, request.BranchId, request.Date });
        return LeaveRequestResponse.From(request, name);
    }

    private static async Task<LeaveRequest> FindAsync(WorkforceSchedulingDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var request = await db.LeaveRequests.FirstOrDefaultAsync(l => l.Id == id && l.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Leave request", id);
        BranchAccess.EnsureCanAccess(user, request.BranchId);
        return request;
    }
}
