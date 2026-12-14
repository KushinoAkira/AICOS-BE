using System.Globalization;
using System.Text;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Messaging;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Infrastructure;
using AICOS.WorkforceScheduling.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.WorkforceScheduling.Api.Features.Payroll;

/// <summary>PUT /pay-rules: the whole rule set of the brand. Rates are VND.</summary>
public sealed record PayRuleRequest(
    decimal? FullTimeDayRate, decimal? PartTimeHourRate, decimal? ReplacementHourRate, decimal? OvertimeAfterHours, decimal? OvertimeMultiplier,
    int? StandardWorkingDays = null, decimal? SundayOvertimeMultiplier = null, bool? InsuranceEnabled = null, decimal? InsuranceRate = null, decimal? FullTimeAllowance = null, bool? AllowanceProrated = null);

/// <summary><see cref="IsConfigured"/> is false until the Brand Admin saves the rules for the first time.</summary>
public sealed record PayRuleResponse(
    bool IsConfigured, decimal? FullTimeDayRate, decimal? PartTimeHourRate, decimal? ReplacementHourRate, decimal? OvertimeAfterHours, decimal? OvertimeMultiplier,
    int? StandardWorkingDays = null, decimal? SundayOvertimeMultiplier = null, bool? InsuranceEnabled = null, decimal? InsuranceRate = null, decimal? FullTimeAllowance = null, bool? AllowanceProrated = null)
{
    public static PayRuleResponse From(PayRule r) =>
        new(true, r.FullTimeDayRate, r.PartTimeHourRate, r.ReplacementHourRate, r.OvertimeAfterHours, r.OvertimeMultiplier,
            r.StandardWorkingDays, r.SundayOvertimeMultiplier, r.InsuranceEnabled, r.InsuranceRate, r.FullTimeAllowance, r.AllowanceProrated);
}

/// <summary>POST /payroll/adjustments. Amount is whole VND: positive adds to the pay, negative deducts.</summary>
public sealed record PayrollAdjustmentRequest(Guid? EmployeeId, DateOnly? WorkDate, decimal? Amount, string? Reason, AdjustmentCategory? Category = null);

public sealed record PayrollAdjustmentResponse(
    Guid Id, Guid EmployeeId, string EmployeeName, Guid BranchId, DateOnly WorkDate, decimal Amount, string Reason, DateTime CreatedAtUtc, Guid? CreatedBy,
    AdjustmentCategory Category = AdjustmentCategory.Other)
{
    public static PayrollAdjustmentResponse From(PayrollAdjustment a, string employeeName) =>
        new(a.Id, a.EmployeeId, employeeName, a.BranchId, a.WorkDate, a.Amount, a.Reason, a.CreatedAtUtc, a.CreatedBy, a.Category);
}

/// <summary>POST /payroll/paid-leave: one day of paid leave of a full-time employee.</summary>
public sealed record PaidLeaveRequest(Guid? EmployeeId, DateOnly? Date, string? Reason);

public sealed record PaidLeaveResponse(Guid Id, Guid EmployeeId, string EmployeeName, Guid BranchId, DateOnly Date, string Reason, DateTime CreatedAtUtc)
{
    public static PaidLeaveResponse From(PaidLeaveDay d, string employeeName) => new(d.Id, d.EmployeeId, employeeName, d.BranchId, d.Date, d.Reason, d.CreatedAtUtc);
}

public sealed record PayrollTotals(
    decimal BasePay, decimal OvertimePay, decimal ReplacementPay, decimal Adjustments, decimal TotalPay, int UnreviewedRecords,
    decimal Allowance = 0, decimal Bonus = 0, decimal InsuranceDeduction = 0, decimal Penalty = 0, decimal Advance = 0, decimal TotalIncome = 0, decimal TotalDeductions = 0);

public sealed record PayrollSummaryResponse(DateOnly From, DateOnly To, Guid? BranchId, PayRuleResponse Rules, List<PayrollLine> Lines, PayrollTotals Totals);

/// <summary>
/// UC-19 Configure Staff Pay Rules and UC-32 Review Payroll Summary and Export Work/Pay Records. Routes: /api/v1/workforce/pay-rules
/// and /api/v1/workforce/payroll. Pay rules: BrandAdmin writes, BranchManager reads. Payroll: BranchManager for their branch, BrandAdmin
/// for any branch or the whole brand. Only approved attendance counts (BR-54); a period with no pay rules configured is refused.
/// </summary>
public static class PayrollEndpoints
{
    public const int MaxPeriodDays = 62;

    public static void MapPayrollEndpoints(this RouteGroupBuilder api)
    {
        var rules = api.MapGroup("/pay-rules").WithTags("Pay rules");
        rules.MapGet("/", GetRulesAsync).RequireAuthorization(AicosPolicies.Management);
        rules.MapPut("/", UpdateRulesAsync).RequireAuthorization(AicosPolicies.AdminOnly);

        var payroll = api.MapGroup("/payroll").WithTags("Payroll");
        payroll.MapGet("/summary", SummaryAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapGet("/export", ExportAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapGet("/records/export", ExportRecordsAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapGet("/adjustments", ListAdjustmentsAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapPost("/adjustments", AddAdjustmentAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapDelete("/adjustments/{id:guid}", RemoveAdjustmentAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapGet("/paid-leave", ListPaidLeaveAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapPost("/paid-leave", AddPaidLeaveAsync).RequireAuthorization(AicosPolicies.Management);
        payroll.MapDelete("/paid-leave/{id:guid}", RemovePaidLeaveAsync).RequireAuthorization(AicosPolicies.Management);
    }

    // ------------------------------------------------------------------ pay rules
    private static async Task<PayRuleResponse> GetRulesAsync(WorkforceSchedulingDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var rule = await db.PayRules.AsNoTracking().FirstOrDefaultAsync(r => r.TenantId == tenantId, ct);
        return rule is null ? new PayRuleResponse(false, null, null, null, null, null) : PayRuleResponse.From(rule);
    }

    private static async Task<PayRuleResponse> UpdateRulesAsync(
        PayRuleRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        if (r.FullTimeDayRate is null or <= 0 or > 100_000_000m)
        {
            errors.Add("FullTimeDayRate", "Full-time day rate must be greater than 0 and at most 100,000,000 VND.");
        }

        if (r.PartTimeHourRate is null or <= 0 or > 10_000_000m)
        {
            errors.Add("PartTimeHourRate", "Part-time hourly rate must be greater than 0 and at most 10,000,000 VND.");
        }

        if (r.ReplacementHourRate is null or <= 0 or > 10_000_000m)
        {
            errors.Add("ReplacementHourRate", "Replacement-shift hourly rate must be greater than 0 and at most 10,000,000 VND.");
        }

        if (r.OvertimeAfterHours is null or < 1 or > 24)
        {
            errors.Add("OvertimeAfterHours", "Overtime starts after 1-24 hours a day.");
        }

        if (r.OvertimeMultiplier is null or < 1 or > 5)
        {
            errors.Add("OvertimeMultiplier", "The overtime multiplier must be between 1 and 5.");
        }

        if (r.StandardWorkingDays is < 1 or > 31)
        {
            errors.Add("StandardWorkingDays", "The standard working days of a month are between 1 and 31.");
        }

        if (r.SundayOvertimeMultiplier is < 1 or > 5)
        {
            errors.Add("SundayOvertimeMultiplier", "The Sunday overtime multiplier must be between 1 and 5.");
        }

        if (r.InsuranceRate is < 0 or > 0.5m)
        {
            errors.Add("InsuranceRate", "The insurance rate is between 0 and 0.5 (0.105 = 10.5%).");
        }

        if (r.FullTimeAllowance is { } fa && (fa is < 0 or > 100_000_000m || fa != decimal.Truncate(fa)))
        {
            errors.Add("FullTimeAllowance", "The monthly allowance is a whole number of VND from 0 to 100,000,000.");
        }

        errors.ThrowIfAny();

        var tenantId = TenantScope.Require(user);
        var rule = await db.PayRules.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        var before = rule is null ? null : Snapshot(rule);
        // The salary fields are optional: left out, an existing rule keeps its value and a new rule gets the default.
        var standardDays = r.StandardWorkingDays ?? rule?.StandardWorkingDays ?? PayRule.DefaultStandardWorkingDays;
        var sundayMultiplier = r.SundayOvertimeMultiplier ?? rule?.SundayOvertimeMultiplier ?? PayRule.DefaultSundayOvertimeMultiplier;
        var insuranceEnabled = r.InsuranceEnabled ?? rule?.InsuranceEnabled ?? true;
        var insuranceRate = r.InsuranceRate ?? rule?.InsuranceRate ?? PayRule.DefaultInsuranceRate;
        var allowance = r.FullTimeAllowance ?? rule?.FullTimeAllowance ?? 0;
        var prorated = r.AllowanceProrated ?? rule?.AllowanceProrated ?? false;
        if (rule is null)
        {
            rule = new PayRule(
                tenantId, r.FullTimeDayRate!.Value, r.PartTimeHourRate!.Value, r.ReplacementHourRate!.Value, r.OvertimeAfterHours!.Value, r.OvertimeMultiplier!.Value,
                standardDays, sundayMultiplier, insuranceEnabled, insuranceRate, allowance, prorated);
            db.PayRules.Add(rule);
        }
        else
        {
            rule.Update(
                r.FullTimeDayRate!.Value, r.PartTimeHourRate!.Value, r.ReplacementHourRate!.Value, r.OvertimeAfterHours!.Value, r.OvertimeMultiplier!.Value,
                standardDays, sundayMultiplier, insuranceEnabled, insuranceRate, allowance, prorated);
        }

        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(
            bus, user, loggers.CreateLogger("AICOS.Workforce.PayRules"), tenantId, "pay_rules.updated", "PayRule", tenantId, before, Snapshot(rule));
        return PayRuleResponse.From(rule);
    }

    private static object Snapshot(PayRule r) => new
    {
        r.FullTimeDayRate, r.PartTimeHourRate, r.ReplacementHourRate, r.OvertimeAfterHours, r.OvertimeMultiplier,
        r.StandardWorkingDays, r.SundayOvertimeMultiplier, r.InsuranceEnabled, r.InsuranceRate, r.FullTimeAllowance, r.AllowanceProrated,
    };

    // ------------------------------------------------------------------ payroll
    private static async Task<PayrollSummaryResponse> SummaryAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, ShopClock shop, Guid? branchId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        await BuildAsync(db, user, directory, shop, branchId, from, to, ct);

    /// <summary>The same figures as a CSV file (UTF-8 with a byte-order mark, so Excel reads the Vietnamese names correctly).</summary>
    private static async Task<IResult> ExportAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, ShopClock shop, Guid? branchId, DateOnly? from, DateOnly? to, string? format, CancellationToken ct)
    {
        var summary = await BuildAsync(db, user, directory, shop, branchId, from, to, ct);

        if (IsExcel(format))
        {
            return Results.File(ExcelExport.Payroll(summary), ExcelExport.ContentType, $"payroll-{summary.From:yyyyMMdd}-{summary.To:yyyyMMdd}.xlsx");
        }

        var csv = new StringBuilder();
        csv.AppendLine(
            "Employee,Contract,Worked days,Paid leave days,Paid days,Regular hours,Overtime hours,Replacement hours,Absences,Unreviewed records,Base pay,Overtime pay,Replacement pay,"
            + "Allowance,Bonus,Insurance deduction,Penalty,Advance,Adjustments,Total income,Total deductions,Total pay");
        foreach (var l in summary.Lines)
        {
            csv.AppendLine(string.Join(',',
                Escape(l.EmployeeName), l.ContractType, l.WorkedDays, l.PaidLeaveDays, l.PaidDays, Number(l.RegularHours), Number(l.OvertimeHours), Number(l.ReplacementHours),
                l.Absences, l.UnreviewedRecords, Number(l.BasePay), Number(l.OvertimePay), Number(l.ReplacementPay), Number(l.Allowance), Number(l.Bonus),
                Number(l.InsuranceDeduction), Number(l.Penalty), Number(l.Advance), Number(l.Adjustments), Number(l.TotalIncome), Number(l.TotalDeductions), Number(l.TotalPay)));
        }

        var t = summary.Totals;
        csv.AppendLine(string.Join(',', "TOTAL", "", "", "", "", "", "", "", "", t.UnreviewedRecords, Number(t.BasePay), Number(t.OvertimePay), Number(t.ReplacementPay),
            Number(t.Allowance), Number(t.Bonus), Number(t.InsuranceDeduction), Number(t.Penalty), Number(t.Advance), Number(t.Adjustments), Number(t.TotalIncome),
            Number(t.TotalDeductions), Number(t.TotalPay)));

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", $"payroll-{summary.From:yyyyMMdd}-{summary.To:yyyyMMdd}.csv");
    }

    internal static async Task<PayrollSummaryResponse> BuildAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, ShopClock shop, Guid? branchId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        if (from is null || to is null)
        {
            errors.Add("from", "Both from and to dates are required (yyyy-MM-dd).");
        }
        else if (from > to)
        {
            errors.Add("from", "'from' must not be later than 'to'.");
        }
        else if (to.Value.DayNumber - from.Value.DayNumber >= MaxPeriodDays)
        {
            errors.Add("from", $"A payroll period covers at most {MaxPeriodDays} days.");
        }

        errors.ThrowIfAny();

        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var rules = await db.PayRules.AsNoTracking().FirstOrDefaultAsync(r => r.TenantId == tenantId, ct)
            ?? throw new BusinessRuleException("payroll.rules_missing", "The Brand Admin has not configured the pay rules yet.");

        var query = db.ShiftAssignments.AsNoTracking().Where(a => a.TenantId == tenantId && a.WorkDate >= from && a.WorkDate <= to);
        if (branch is not null)
        {
            query = query.Where(a => a.BranchId == branch);
        }

        var assignments = await query.ToListAsync(ct);
        var adjustmentQuery = db.PayrollAdjustments.AsNoTracking().Where(a => a.TenantId == tenantId && a.WorkDate >= from && a.WorkDate <= to);
        if (branch is not null)
        {
            adjustmentQuery = adjustmentQuery.Where(a => a.BranchId == branch);
        }

        var adjustments = await adjustmentQuery.ToListAsync(ct);
        var leaveQuery = db.PaidLeaveDays.AsNoTracking().Where(d => d.TenantId == tenantId && d.Date >= from && d.Date <= to);
        if (branch is not null)
        {
            leaveQuery = leaveQuery.Where(d => d.BranchId == branch);
        }

        var leaves = await leaveQuery.ToListAsync(ct);
        var employeeIds = assignments.Select(a => a.EmployeeId).Concat(adjustments.Select(a => a.EmployeeId)).Concat(leaves.Select(d => d.EmployeeId)).Distinct().ToList();
        var employees = await db.Employees.AsNoTracking().Where(e => employeeIds.Contains(e.Id) && e.Role != ManagerRole).ToListAsync(ct);
        var now = shop.UtcNow;

        var lines = employees
            .Select(e => PayrollCalculator.Calculate(
                e, assignments.Where(a => a.EmployeeId == e.Id).ToList(), rules, a => shop.ToUtc(a.WorkDate, a.EndTime) <= now,
                adjustmentItems: adjustments.Where(x => x.EmployeeId == e.Id).ToList(), paidLeaveDates: leaves.Where(d => d.EmployeeId == e.Id).Select(d => d.Date).ToList()))
            .OrderBy(l => l.EmployeeName)
            .ToList();

        var totals = new PayrollTotals(
            lines.Sum(l => l.BasePay), lines.Sum(l => l.OvertimePay), lines.Sum(l => l.ReplacementPay), lines.Sum(l => l.Adjustments), lines.Sum(l => l.TotalPay), lines.Sum(l => l.UnreviewedRecords),
            lines.Sum(l => l.Allowance), lines.Sum(l => l.Bonus), lines.Sum(l => l.InsuranceDeduction), lines.Sum(l => l.Penalty), lines.Sum(l => l.Advance),
            lines.Sum(l => l.TotalIncome), lines.Sum(l => l.TotalDeductions));
        return new PayrollSummaryResponse(from!.Value, to!.Value, branch, PayRuleResponse.From(rules), lines, totals);
    }

    // ------------------------------------------------------------------ work records export (FR-28)
    /// <summary>One CSV row per scheduled shift of the period: what was scheduled, what was recorded, how it was reviewed and whether it is paid.</summary>
    private static async Task<IResult> ExportRecordsAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, ShopClock shop, Guid? branchId, DateOnly? from, DateOnly? to, string? format, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var query = db.ShiftAssignments.AsNoTracking().Where(a => a.TenantId == tenantId && a.WorkDate >= from && a.WorkDate <= to);
        if (branch is not null)
        {
            query = query.Where(a => a.BranchId == branch);
        }

        var assignments = await query.OrderBy(a => a.WorkDate).ThenBy(a => a.StartTime).ToListAsync(ct);
        var employeeIds = assignments.Select(a => a.EmployeeId).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => employeeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);

        if (IsExcel(format))
        {
            var records = assignments.Select(a => new ExcelExport.RecordRow(
                a.WorkDate, names.GetValueOrDefault(a.EmployeeId, "?"), a.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture), a.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                a.Status, a.IsReplacement, Local(shop, a.EffectiveCheckInUtc), Local(shop, a.EffectiveCheckOutUtc), a.WorkedHours, a.IsAbsent, a.ReviewStatus, a.CountsForPayroll)).ToList();
            return Results.File(ExcelExport.Records(records), ExcelExport.ContentType, $"work-records-{from:yyyyMMdd}-{to:yyyyMMdd}.xlsx");
        }

        var csv = new StringBuilder();
        csv.AppendLine("Date,Employee,Shift start,Shift end,Assignment,Replacement,Check-in,Check-out,Worked hours,Absent,Review,Counts for payroll");
        foreach (var a in assignments)
        {
            csv.AppendLine(string.Join(',',
                a.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Escape(names.GetValueOrDefault(a.EmployeeId, "?")),
                a.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture), a.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture), a.Status,
                a.IsReplacement ? "yes" : "no", Local(shop, a.EffectiveCheckInUtc), Local(shop, a.EffectiveCheckOutUtc), Number(a.WorkedHours),
                a.IsAbsent ? "yes" : "no", a.ReviewStatus, a.CountsForPayroll ? "yes" : "no"));
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", $"work-records-{from:yyyyMMdd}-{to:yyyyMMdd}.csv");
    }

    private static bool IsExcel(string? format) => string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase);

    private static string Local(ShopClock shop, DateTime? utc) =>
        utc is null ? string.Empty : shop.ToLocal(utc.Value).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ payroll adjustments (BR-56)
    private static async Task<List<PayrollAdjustmentResponse>> ListAdjustmentsAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, Guid? branchId, Guid? employeeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var query = db.PayrollAdjustments.AsNoTracking().Where(a => a.TenantId == tenantId && a.WorkDate >= from && a.WorkDate <= to);
        if (branch is not null)
        {
            query = query.Where(a => a.BranchId == branch);
        }

        if (employeeId is not null)
        {
            query = query.Where(a => a.EmployeeId == employeeId);
        }

        var rows = await query.OrderBy(a => a.WorkDate).ThenBy(a => a.CreatedAtUtc).ToListAsync(ct);
        var ids = rows.Select(a => a.EmployeeId).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        return rows.Select(a => PayrollAdjustmentResponse.From(a, names.GetValueOrDefault(a.EmployeeId, "?"))).ToList();
    }

    /// <summary>A bonus or deduction for one employee on one day. Counts in the payroll of the period that covers the day. Audited.</summary>
    private static async Task<IResult> AddAdjustmentAsync(
        PayrollAdjustmentRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, ShopClock shop, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "EmployeeId", r.EmployeeId, "Employee");
        CommonRules.Required(errors, "Reason", r.Reason, "Reason", PayrollAdjustment.ReasonMaxLength);
        if (r.WorkDate is null)
        {
            errors.Add("WorkDate", "WorkDate is required (yyyy-MM-dd).");
        }
        else if (r.WorkDate > shop.Today)
        {
            errors.Add("WorkDate", "An adjustment cannot be dated in the future.");
        }

        if (r.Amount is null or 0 || Math.Abs(r.Amount.Value) > MaxAdjustment || r.Amount != decimal.Truncate(r.Amount.Value))
        {
            errors.Add("Amount", $"Amount is a whole number of VND, not 0, and at most {MaxAdjustment:N0} up or down.");
        }
        else if (!PayrollAdjustment.SignFits(r.Category ?? AdjustmentCategory.Other, r.Amount.Value))
        {
            errors.Add("Amount", "A bonus or allowance is a positive amount; a penalty or advance is a negative amount.");
        }

        if (r.Category is not null && !Enum.IsDefined(r.Category.Value))
        {
            errors.Add("Category", "Category is Bonus, Penalty, Advance, Allowance or Other.");
        }

        errors.ThrowIfAny();

        var tenantId = TenantScope.Require(user);
        var employee = await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == r.EmployeeId && e.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Employee", r.EmployeeId!);
        BranchAccess.EnsureCanAccess(user, employee.BranchId);
        if (employee.IsManager)
        {
            throw new BusinessRuleException("payroll.manager_adjustment", "A branch manager's bonus or deduction is set by the brand admin when the managers' payroll is finalized.");
        }

        PayrollPeriodEndpoints.EnsureManagerPaysStaff(user);
        await PayrollLock.EnsureOpenAsync(db, tenantId, employee.BranchId, r.WorkDate!.Value, ct);

        var adjustment = new PayrollAdjustment(tenantId, employee.BranchId, employee.Id, r.WorkDate!.Value, r.Amount!.Value, r.Reason!.Trim(), r.Category ?? AdjustmentCategory.Other);
        db.PayrollAdjustments.Add(adjustment);
        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(
            bus, user, loggers.CreateLogger("AICOS.Workforce.Payroll"), tenantId, "payroll_adjustment.added", "PayrollAdjustment", adjustment.Id, null, AdjustmentSnapshot(adjustment));

        return Results.Created($"/api/v1/workforce/payroll/adjustments/{adjustment.Id}", PayrollAdjustmentResponse.From(adjustment, employee.FullName));
    }

    private static async Task<IResult> RemoveAdjustmentAsync(
        Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var adjustment = await db.PayrollAdjustments.FirstOrDefaultAsync(a => a.Id == id && a.TenantId == tenantId, ct) ?? throw new NotFoundException("Payroll adjustment", id);
        BranchAccess.EnsureCanAccess(user, adjustment.BranchId);
        PayrollPeriodEndpoints.EnsureManagerPaysStaff(user);
        await PayrollLock.EnsureOpenAsync(db, tenantId, adjustment.BranchId, adjustment.WorkDate, ct);

        var before = AdjustmentSnapshot(adjustment);
        db.PayrollAdjustments.Remove(adjustment);
        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(bus, user, loggers.CreateLogger("AICOS.Workforce.Payroll"), tenantId, "payroll_adjustment.removed", "PayrollAdjustment", id, before);
        return Results.NoContent();
    }

    private static object AdjustmentSnapshot(PayrollAdjustment a) => new { a.EmployeeId, a.BranchId, a.WorkDate, a.Amount, a.Reason, Category = a.Category.ToString() };

    // ------------------------------------------------------------------ paid leave days
    private static async Task<List<PaidLeaveResponse>> ListPaidLeaveAsync(
        WorkforceSchedulingDbContext db, ICurrentUser user, IBranchDirectory directory, Guid? branchId, Guid? employeeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        var tenantId = TenantScope.Require(user);
        var branch = await WorkforceScope.FilterAsync(user, directory, branchId, ct);
        var query = db.PaidLeaveDays.AsNoTracking().Where(d => d.TenantId == tenantId && d.Date >= from && d.Date <= to);
        if (branch is not null)
        {
            query = query.Where(d => d.BranchId == branch);
        }

        if (employeeId is not null)
        {
            query = query.Where(d => d.EmployeeId == employeeId);
        }

        var rows = await query.OrderBy(d => d.Date).ThenBy(d => d.CreatedAtUtc).ToListAsync(ct);
        var ids = rows.Select(d => d.EmployeeId).Distinct().ToList();
        var names = await db.Employees.AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.FullName, ct);
        return rows.Select(d => PaidLeaveResponse.From(d, names.GetValueOrDefault(d.EmployeeId, "?"))).ToList();
    }

    /// <summary>A day of paid leave of a full-time employee of the manager's branch. Counts as a paid working day of the period that covers the date. Audited.</summary>
    private static async Task<IResult> AddPaidLeaveAsync(
        PaidLeaveRequest r, WorkforceSchedulingDbContext db, ICurrentUser user, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "EmployeeId", r.EmployeeId, "Employee");
        CommonRules.Required(errors, "Reason", r.Reason, "Reason", PaidLeaveDay.ReasonMaxLength);
        if (r.Date is null)
        {
            errors.Add("Date", "Date is required (yyyy-MM-dd).");
        }

        errors.ThrowIfAny();

        var tenantId = TenantScope.Require(user);
        var employee = await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == r.EmployeeId && e.TenantId == tenantId, ct)
            ?? throw new NotFoundException("Employee", r.EmployeeId!);
        BranchAccess.EnsureCanAccess(user, employee.BranchId);
        PayrollPeriodEndpoints.EnsureManagerPaysStaff(user);
        if (employee.IsManager || employee.ContractType != ContractType.FullTime)
        {
            throw new BusinessRuleException("payroll.paid_leave_full_time_only", "Paid leave days are for full-time employees only.");
        }

        await PayrollLock.EnsureOpenAsync(db, tenantId, employee.BranchId, r.Date!.Value, ct);
        if (await db.PaidLeaveDays.AnyAsync(d => d.EmployeeId == employee.Id && d.Date == r.Date, ct))
        {
            throw new ConflictException("This employee already has a paid leave day on that date.", "payroll.paid_leave_duplicate");
        }

        var day = new PaidLeaveDay(tenantId, employee.BranchId, employee.Id, r.Date!.Value, r.Reason!.Trim());
        db.PaidLeaveDays.Add(day);
        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(
            bus, user, loggers.CreateLogger("AICOS.Workforce.Payroll"), tenantId, "paid_leave.added", "PaidLeaveDay", day.Id, null, new { day.EmployeeId, day.BranchId, day.Date, day.Reason });
        return Results.Created($"/api/v1/workforce/payroll/paid-leave/{day.Id}", PaidLeaveResponse.From(day, employee.FullName));
    }

    private static async Task<IResult> RemovePaidLeaveAsync(
        Guid id, WorkforceSchedulingDbContext db, ICurrentUser user, IEventBus bus, ILoggerFactory loggers, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var day = await db.PaidLeaveDays.FirstOrDefaultAsync(d => d.Id == id && d.TenantId == tenantId, ct) ?? throw new NotFoundException("Paid leave day", id);
        BranchAccess.EnsureCanAccess(user, day.BranchId);
        PayrollPeriodEndpoints.EnsureManagerPaysStaff(user);
        await PayrollLock.EnsureOpenAsync(db, tenantId, day.BranchId, day.Date, ct);

        var before = new { day.EmployeeId, day.BranchId, day.Date, day.Reason };
        db.PaidLeaveDays.Remove(day);
        await db.SaveChangesAsync(ct);
        await AuditTrail.PublishAsync(bus, user, loggers.CreateLogger("AICOS.Workforce.Payroll"), tenantId, "paid_leave.removed", "PaidLeaveDay", id, before);
        return Results.NoContent();
    }

    private const decimal MaxAdjustment = 50_000_000m;

    /// <summary>Branch managers have a monthly salary paid by the brand admin: never part of the staff payroll.</summary>
    private const string ManagerRole = "BranchManager";

    private static void ValidatePeriod(DateOnly? from, DateOnly? to)
    {
        if (from is null || to is null)
        {
            throw new ValidationFailedException("from", "Both from and to dates are required (yyyy-MM-dd).");
        }

        if (from > to || to.Value.DayNumber - from.Value.DayNumber >= MaxPeriodDays)
        {
            throw new ValidationFailedException("from", $"The period must be ordered and at most {MaxPeriodDays} days.");
        }
    }

    private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Quotes a text field and neutralises spreadsheet formulas, so an employee name cannot run code when the file is opened.</summary>
    internal static string Escape(string value)
    {
        var safe = value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" + value : value;
        return $"\"{safe.Replace("\"", "\"\"")}\"";
    }
}
