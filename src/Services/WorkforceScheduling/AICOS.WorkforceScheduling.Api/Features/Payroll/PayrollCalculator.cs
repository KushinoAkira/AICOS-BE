using System.Text.Json.Serialization;
using AICOS.WorkforceScheduling.Api.Domain;

namespace AICOS.WorkforceScheduling.Api.Features.Payroll;

/// <summary>
/// One employee's pay for a period. <see cref="TotalIncome"/> = base + overtime + replacement + allowance + bonus; <see cref="TotalDeductions"/> =
/// insurance + penalty + advance; <see cref="TotalPay"/> (the net pay) is the difference, never below zero. <see cref="Adjustments"/> is the signed
/// sum of the manual adjustments (kept for older clients); the allowance, bonus, penalty and advance columns split them by category.
/// </summary>
public sealed record PayrollLine(
    Guid EmployeeId,
    string EmployeeName,
    Guid BranchId,
    ContractType ContractType,
    int WorkedDays,
    double RegularHours,
    double OvertimeHours,
    double ReplacementHours,
    int Absences,
    int UnreviewedRecords,
    decimal BasePay,
    decimal OvertimePay,
    decimal ReplacementPay,
    decimal Adjustments,
    decimal TotalPay,
    int PaidDays = 0,
    int PaidLeaveDays = 0,
    decimal Allowance = 0,
    decimal Bonus = 0,
    decimal InsuranceDeduction = 0,
    decimal Penalty = 0,
    decimal Advance = 0,
    decimal TotalIncome = 0,
    decimal TotalDeductions = 0)
{
    /// <summary>Income minus deductions before the floor at zero: negative when the deductions exceed the income.</summary>
    public decimal GrossPay => TotalIncome - TotalDeductions;

    [JsonIgnore]
    public PayrollBreakdown Breakdown => new(PaidDays, PaidLeaveDays, Allowance, Bonus, InsuranceDeduction, Penalty, Advance);
}

/// <summary>
/// Pay calculation (BR-53), a pure function of the pay rules, the employee's own rates and the approved attendance records (BR-54).
/// Full-time with a base salary: base / standard working days x paid days (attendance days plus paid leave days, at most the standard days);
/// without one, the day rate of the pay rules per working day. Overtime is the hours beyond the daily threshold, at the hourly equivalent
/// of the pay x the multiplier (a Sunday has its own multiplier). Part-time: hours x hourly rate. Every approved replacement hour earns the
/// replacement rate, whatever the contract (BR-52). Insurance is a share of the base salary of a full-time employee. Unreviewed records
/// are not paid and are counted.
/// </summary>
public static class PayrollCalculator
{
    public static PayrollLine Calculate(
        Employee employee, IReadOnlyList<ShiftAssignment> records, PayRule rules, Func<ShiftAssignment, bool> hasEnded, decimal adjustments = 0,
        IReadOnlyCollection<PayrollAdjustment>? adjustmentItems = null, IReadOnlyCollection<DateOnly>? paidLeaveDates = null)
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

        // The hourly pay overtime is paid on, and the multiplier of each day.
        var hourly = fullTime
            ? salary is not null ? salary.Value / standardDays / 8m : rules.FullTimeDayRate / rules.OvertimeAfterHours
            : employee.HourlyRate is > 0 ? employee.HourlyRate.Value : rules.PartTimeHourRate;

        // Hours beyond the daily threshold are overtime for everyone (BR-53, "applicable overtime requirements").
        var threshold = (double)rules.OvertimeAfterHours;
        double regular = 0, overtime = 0;
        decimal overtimePay = 0;
        foreach (var (date, hours) in regularByDate)
        {
            regular += Math.Min(hours, threshold);
            var extra = Math.Max(0, hours - threshold);
            overtime += extra;
            overtimePay += (decimal)extra * hourly * (date.DayOfWeek == DayOfWeek.Sunday ? rules.SundayOvertimeMultiplier : rules.OvertimeMultiplier);
        }

        var basePay = fullTime
            ? salary is not null ? salary.Value * paidDays / standardDays : paidDays * rules.FullTimeDayRate
            : (decimal)regular * hourly;

        var replacementPay = (decimal)replacementHours * rules.ReplacementHourRate;
        basePay = Money(basePay);
        overtimePay = Money(overtimePay);
        replacementPay = Money(replacementPay);

        var items = adjustmentItems ?? LegacyAdjustment(adjustments);
        decimal allowanceAdj = 0, bonus = 0, penalty = 0, advance = 0;
        foreach (var a in items)
        {
            switch (a.Category)
            {
                case AdjustmentCategory.Allowance: allowanceAdj += a.Amount; break;
                case AdjustmentCategory.Bonus: bonus += a.Amount; break;
                case AdjustmentCategory.Penalty: penalty -= a.Amount; break;
                case AdjustmentCategory.Advance: advance -= a.Amount; break;
                default:
                    if (a.Amount > 0) { bonus += a.Amount; } else { penalty -= a.Amount; }
                    break;
            }
        }

        var fixedAllowance = salary is not null && paidDays > 0
            ? rules.AllowanceProrated ? Money(rules.FullTimeAllowance * paidDays / standardDays) : rules.FullTimeAllowance
            : 0;
        var allowance = allowanceAdj + fixedAllowance;
        var insurance = salary is not null && paidDays > 0 && rules.InsuranceEnabled ? Money(salary.Value * rules.InsuranceRate) : 0;

        var income = basePay + overtimePay + replacementPay + allowance + bonus;
        var deductions = insurance + penalty + advance;
        var signedAdjustments = items.Sum(a => a.Amount);

        return new PayrollLine(
            employee.Id,
            employee.FullName,
            employee.BranchId,
            employee.ContractType,
            days,
            Math.Round(regular, 2),
            Math.Round(overtime, 2),
            Math.Round(replacementHours, 2),
            records.Count(a => a.IsAbsent && a.ReviewStatus == AttendanceReviewStatus.Approved),
            records.Count(a => ShiftAssignment.ActiveStatuses.Contains(a.Status) && a.ReviewStatus == AttendanceReviewStatus.Unreviewed && hasEnded(a)),
            basePay,
            overtimePay,
            replacementPay,
            signedAdjustments,
            Math.Max(0, income - deductions),
            paidDays,
            leaveDays,
            allowance,
            bonus,
            insurance,
            penalty,
            advance,
            income,
            deductions);
    }

    /// <summary>A bare signed amount from an older caller is an adjustment of category Other.</summary>
    private static IReadOnlyCollection<PayrollAdjustment> LegacyAdjustment(decimal amount) =>
        amount == 0 ? [] : [new PayrollAdjustment(Guid.Empty, Guid.Empty, Guid.Empty, default, amount, "adjustment")];

    internal static decimal Money(decimal value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);
}
