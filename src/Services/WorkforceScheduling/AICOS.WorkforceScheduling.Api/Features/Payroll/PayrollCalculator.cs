using System.Text.Json.Serialization;
using AICOS.WorkforceScheduling.Api.Domain;

namespace AICOS.WorkforceScheduling.Api.Features.Payroll;

/// <summary>
/// One employee's pay for a period. <see cref="TotalIncome"/> = base + replacement + allowance + bonus + attendance bonus; <see cref="TotalDeductions"/> =
/// advance; <see cref="TotalPay"/> (the net pay) is the difference, never below zero. <see cref="Adjustments"/> is the signed
/// sum of the manual adjustments (kept for older clients); the allowance, bonus and advance columns split them by category.
/// </summary>
public sealed record PayrollLine(
    Guid EmployeeId,
    string EmployeeName,
    Guid BranchId,
    ContractType ContractType,
    int WorkedDays,
    double RegularHours,
    double ReplacementHours,
    int Absences,
    int UnreviewedRecords,
    decimal BasePay,
    decimal ReplacementPay,
    decimal Adjustments,
    decimal TotalPay,
    int PaidDays = 0,
    int PaidLeaveDays = 0,
    decimal Allowance = 0,
    decimal Bonus = 0,
    decimal AttendanceBonus = 0,
    decimal Advance = 0,
    decimal TotalIncome = 0,
    decimal TotalDeductions = 0,
    int LateCount = 0)
{
    /// <summary>Income minus deductions before the floor at zero: negative when the deductions exceed the income.</summary>
    public decimal GrossPay => TotalIncome - TotalDeductions;

    [JsonIgnore]
    public PayrollBreakdown Breakdown => new(PaidDays, PaidLeaveDays, Allowance, Bonus, AttendanceBonus, Advance);
}

/// <summary>
/// Pay calculation (BR-53), a pure function of the pay rules, the employee's own rates and the approved attendance records (BR-54).
/// Full-time with a base salary: base / standard working days x paid days (attendance days plus paid leave days, at most the standard days);
/// without one, the day rate of the pay rules per working day. Part-time: every approved hour x hourly rate, with no multiplier. Every approved
/// replacement hour earns the replacement rate, whatever the contract (BR-52). Unreviewed records are not paid and are counted.
/// </summary>
public static class PayrollCalculator
{
    public static PayrollLine Calculate(
        Employee employee, IReadOnlyList<ShiftAssignment> records, PayRule rules, Func<ShiftAssignment, bool> hasEnded, decimal adjustments = 0,
        IReadOnlyCollection<PayrollAdjustment>? adjustmentItems = null, IReadOnlyCollection<DateOnly>? paidLeaveDates = null,
        Func<ShiftAssignment, DateTime>? scheduledStartUtc = null)
    {
        var payable = records.Where(a => a.CountsForPayroll && !a.IsAbsent && a.WorkedHours > 0).ToList();
        var regularByDate = payable.Where(a => !a.IsReplacement).GroupBy(a => a.WorkDate).ToDictionary(g => g.Key, g => g.Sum(a => a.WorkedHours));
        var replacementHours = payable.Where(a => a.IsReplacement).Sum(a => a.WorkedHours);

        var fullTime = employee.ContractType == ContractType.FullTime;
        var salary = fullTime && employee.BaseSalary is > 0 ? employee.BaseSalary : null;
        var standardDays = Math.Max(1, rules.StandardWorkingDays);

        var days = regularByDate.Count;
        var leaveDays = fullTime ? (paidLeaveDates ?? []).Distinct().Count(d => !regularByDate.ContainsKey(d)) : 0;
        var paidDays = fullTime ? days + leaveDays : days;
        if (salary is not null)
        {
            paidDays = Math.Min(paidDays, standardDays);
        }

        var hourly = employee.HourlyRate is > 0 ? employee.HourlyRate.Value : rules.PartTimeHourRate;
        var regular = regularByDate.Values.Sum();

        var basePay = fullTime
            ? salary is not null ? salary.Value * paidDays / standardDays : paidDays * rules.FullTimeDayRate
            : (decimal)regular * hourly;

        var replacementPay = (decimal)replacementHours * rules.ReplacementHourRate;
        basePay = Money(basePay);
        replacementPay = Money(replacementPay);

        var items = adjustmentItems ?? LegacyAdjustment(adjustments);
        decimal allowanceAdj = 0, bonus = 0, advance = 0;
        foreach (var a in items)
        {
            switch (a.Category)
            {
                case AdjustmentCategory.Allowance: allowanceAdj += a.Amount; break;
                case AdjustmentCategory.Bonus: bonus += a.Amount; break;
                case AdjustmentCategory.Advance or AdjustmentCategory.Penalty: advance -= a.Amount; break;
                default:
                    if (a.Amount > 0) { bonus += a.Amount; } else { advance -= a.Amount; }
                    break;
            }
        }

        var fixedAllowance = salary is not null && paidDays > 0
            ? rules.AllowanceProrated ? Money(rules.FullTimeAllowance * paidDays / standardDays) : rules.FullTimeAllowance
            : 0;
        var allowance = allowanceAdj + fixedAllowance;

        // The attendance bonus: full-time only, from the approved check-ins that came later than the grace after the shift start.
        var lateCount = 0;
        decimal attendanceBonus = 0;
        if (fullTime && paidDays > 0 && rules.AttendanceBonus > 0 && scheduledStartUtc is not null)
        {
            lateCount = payable.Count(a => a.EffectiveCheckInUtc is { } checkIn
                && Math.Floor((checkIn - scheduledStartUtc(a)).TotalMinutes) > rules.AttendanceLateGraceMinutes);
            attendanceBonus = Math.Max(0, rules.AttendanceBonus - lateCount * rules.AttendanceBonusStep);
        }

        var income = basePay + replacementPay + allowance + bonus + attendanceBonus;
        var deductions = advance;
        var signedAdjustments = items.Sum(a => a.Amount);

        return new PayrollLine(
            employee.Id,
            employee.FullName,
            employee.BranchId,
            employee.ContractType,
            days,
            Math.Round(regular, 2),
            Math.Round(replacementHours, 2),
            records.Count(a => a.IsAbsent && a.ReviewStatus == AttendanceReviewStatus.Approved),
            records.Count(a => ShiftAssignment.ActiveStatuses.Contains(a.Status) && a.ReviewStatus == AttendanceReviewStatus.Unreviewed && hasEnded(a)),
            basePay,
            replacementPay,
            signedAdjustments,
            Math.Max(0, income - deductions),
            paidDays,
            leaveDays,
            allowance,
            bonus,
            attendanceBonus,
            advance,
            income,
            deductions,
            lateCount);
    }

    /// <summary>A bare signed amount from an older caller is an adjustment of category Other.</summary>
    private static IReadOnlyCollection<PayrollAdjustment> LegacyAdjustment(decimal amount) =>
        amount == 0 ? [] : [new PayrollAdjustment(Guid.Empty, Guid.Empty, Guid.Empty, default, amount, "adjustment")];

    internal static decimal Money(decimal value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);
}
