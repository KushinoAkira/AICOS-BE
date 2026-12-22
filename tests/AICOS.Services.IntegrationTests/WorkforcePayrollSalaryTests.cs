using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;
using AICOS.WorkforceScheduling.Api.Domain;
using AICOS.WorkforceScheduling.Api.Features.Payroll;

namespace AICOS.Services.IntegrationTests;

/// <summary>
/// The redesigned payroll: monthly base salary / standard working days for full-time staff, hourly rate for part-time, paid leave, allowance
/// and categorized adjustments (no overtime, no insurance). The calculator tests use the sample table of the proposal.
/// </summary>
public sealed class WorkforcePayrollSalaryTests : WorkforceTestBase
{
    private const string Payroll = $"{Api}/payroll";
    private const string Adjustments = $"{Payroll}/adjustments";
    private const string Leave = $"{Payroll}/paid-leave";
    private const string Periods = $"{Payroll}/periods";

    // 26 standard days, part-time 25,000/h, replacement 30,000/h, allowance 600,000.
    private static readonly PayRule Rules = new(Guid.NewGuid(), 300_000, 25_000, 30_000, 26, 600_000);

    private static Employee FullTime(decimal? salary, string name = "FT")
    {
        var e = new Employee(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, AicosRoles.Barista, null, null, ContractType.FullTime);
        e.SetPay(salary, null);
        return e;
    }

    private static Employee PartTime(decimal? rate = null)
    {
        var e = new Employee(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PT", AicosRoles.Barista, null, null, ContractType.PartTime);
        e.SetPay(null, rate);
        return e;
    }

    private static ShiftAssignment Worked(Employee employee, DateOnly date, int inHour, int outHour, bool replacement = false)
    {
        var shift = new WorkShift(Guid.NewGuid(), employee.BranchId, "S", new TimeOnly(0, 0), new TimeOnly(23, 0));
        var assignment = replacement
            ? new ShiftAssignment(Guid.NewGuid(), employee.BranchId, employee.Id, shift.Id, date, new TimeOnly(inHour, 0), new TimeOnly(outHour, 0), Guid.NewGuid())
            : new ShiftAssignment(Guid.NewGuid(), employee.BranchId, employee.Id, shift, date);
        assignment.CheckIn(date.ToDateTime(new TimeOnly(inHour, 0), DateTimeKind.Utc));
        assignment.CheckOut(date.ToDateTime(new TimeOnly(outHour, 0), DateTimeKind.Utc));
        assignment.ApproveAsRecorded(null, null, DateTime.UtcNow);
        return assignment;
    }

    /// <summary>The first <paramref name="count"/> days from Monday 2 Nov 2026 that are not Sundays.</summary>
    private static List<DateOnly> Weekdays(int count) =>
        Enumerable.Range(0, 60).Select(i => Monday.AddDays(i)).Where(d => d.DayOfWeek != DayOfWeek.Sunday).Take(count).ToList();

    private static PayrollAdjustment Adj(AdjustmentCategory category, decimal amount) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Monday, amount, "x", category);

    // ------------------------------------------------------------------ the sample table
    [Fact]
    public void An_full_time_26_paid_days_with_bonus_and_advance()
    {
        var an = FullTime(7_500_000);
        var records = Weekdays(25).Select(d => Worked(an, d, 7, 15)).ToList();
        var leave = new[] { Monday.AddDays(6) };                                                                 // a Sunday nobody worked
        var items = new[] { Adj(AdjustmentCategory.Bonus, 200_000), Adj(AdjustmentCategory.Advance, -500_000) };

        var line = PayrollCalculator.Calculate(an, records, Rules, _ => true, adjustmentItems: items, paidLeaveDates: leave);

        line.WorkedDays.Should().Be(25);
        line.PaidLeaveDays.Should().Be(1);
        line.PaidDays.Should().Be(26);
        line.BasePay.Should().Be(7_500_000);
        line.Allowance.Should().Be(600_000);
        line.Bonus.Should().Be(200_000);
        line.TotalIncome.Should().Be(8_300_000);
        line.Advance.Should().Be(500_000);
        line.TotalDeductions.Should().Be(500_000);
        line.TotalPay.Should().Be(7_800_000);
    }

    [Fact]
    public void Binh_full_time_24_paid_days()
    {
        var binh = FullTime(7_000_000, "Bình");
        var records = Weekdays(24).Select(d => Worked(binh, d, 7, 15)).ToList();

        var line = PayrollCalculator.Calculate(binh, records, Rules, _ => true);

        line.PaidDays.Should().Be(24);
        line.BasePay.Should().Be(6_461_538);
        line.Allowance.Should().Be(600_000);
        line.TotalIncome.Should().Be(7_061_538);
        line.TotalDeductions.Should().Be(0);
        line.TotalPay.Should().Be(7_061_538);
    }

    [Fact]
    public void The_allowance_is_paid_in_full_or_by_paid_days_as_the_brand_admin_chooses()
    {
        var binh = FullTime(7_000_000, "Bình");
        var records = Weekdays(24).Select(d => Worked(binh, d, 7, 15)).ToList();
        var prorated = new PayRule(Guid.NewGuid(), 300_000, 25_000, 30_000, 26, 600_000, allowanceProrated: true);

        var full = PayrollCalculator.Calculate(binh, records, Rules, _ => true);
        var byDays = PayrollCalculator.Calculate(binh, records, prorated, _ => true);

        full.Allowance.Should().Be(600_000);
        full.TotalIncome.Should().Be(7_061_538);
        byDays.Allowance.Should().Be(553_846);                 // 600,000 x 24 / 26
        byDays.TotalIncome.Should().Be(7_015_384);
        byDays.TotalPay.Should().Be(7_015_384);
    }

    [Fact]
    public async Task The_brand_admin_saves_the_allowance_mode_and_it_defaults_to_paid_in_full()
    {
        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, fullTimeAllowance = 600_000 }).ShouldBe(200);
        (await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules")).GetProperty("allowanceProrated").GetBoolean().Should().BeFalse();

        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, allowanceProrated = true }).ShouldBe(200);
        var rules = await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules");
        rules.GetProperty("allowanceProrated").GetBoolean().Should().BeTrue();
        rules.GetProperty("fullTimeAllowance").GetDecimal().Should().Be(600_000);       // left out: kept
        await Manager.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000 }).ShouldBe(403);
    }

    [Fact]
    public void Chi_part_time_all_hours_at_the_hourly_rate_plus_replacement()
    {
        var chi = PartTime();
        var days = Weekdays(10);
        var records = new List<ShiftAssignment>();
        records.AddRange(days.Take(8).Select(d => Worked(chi, d, 7, 15)));            // 8 x 8 h = 64 h
        records.Add(Worked(chi, days[8], 8, 12));                                     // 4 h
        records.Add(Worked(chi, days[9], 7, 19));                                     // 12 h, all at the same rate
        records.Add(Worked(chi, Monday.AddDays(30), 8, 16, replacement: true));       // 8 h replacement

        var line = PayrollCalculator.Calculate(chi, records, Rules, _ => true);

        line.RegularHours.Should().Be(80);
        line.ReplacementHours.Should().Be(8);
        line.BasePay.Should().Be(2_000_000);
        line.ReplacementPay.Should().Be(240_000);
        line.Allowance.Should().Be(0);
        line.TotalDeductions.Should().Be(0);
        line.TotalPay.Should().Be(2_240_000);
    }

    // ------------------------------------------------------------------ more calculator rules
    [Fact]
    public void Without_a_base_salary_a_full_time_employee_keeps_the_day_rate_and_gets_no_allowance()
    {
        var e = FullTime(null);
        var records = new[] { Worked(e, Monday, 7, 15), Worked(e, Monday.AddDays(1), 7, 17) };

        var line = PayrollCalculator.Calculate(e, records, Rules, _ => true);

        line.BasePay.Should().Be(600_000);
        line.Allowance.Should().Be(0);
        line.TotalPay.Should().Be(600_000);
    }

    [Fact]
    public void Deductions_larger_than_the_income_leave_nothing_to_pay()
    {
        var e = FullTime(7_800_000);
        var items = new[] { Adj(AdjustmentCategory.Advance, -5_000_000) };

        var line = PayrollCalculator.Calculate(e, [Worked(e, Monday, 7, 15)], Rules, _ => true, adjustmentItems: items);

        line.TotalPay.Should().Be(0);
        line.GrossPay.Should().BeNegative();
        line.TotalDeductions.Should().BeGreaterThan(line.TotalIncome);
    }

    [Fact]
    public void A_paid_leave_day_that_has_attendance_counts_once_and_paid_days_never_exceed_the_standard_days()
    {
        var e = FullTime(7_800_000);
        var records = Weekdays(26).Select(d => Worked(e, d, 7, 15)).ToList();

        var line = PayrollCalculator.Calculate(e, records, Rules, _ => true, paidLeaveDates: [Monday, Monday, Monday.AddDays(6)]);

        line.PaidLeaveDays.Should().Be(1);                                  // Monday has attendance, the Sunday does not
        line.PaidDays.Should().Be(26);                                      // 27 days capped at 26
        line.BasePay.Should().Be(7_800_000);
    }

    [Fact]
    public void Paid_leave_does_not_apply_to_part_time_and_a_personal_hourly_rate_replaces_the_brand_rate()
    {
        var e = PartTime(40_000);

        var line = PayrollCalculator.Calculate(e, [Worked(e, Monday, 7, 17)], Rules, _ => true, paidLeaveDates: [Monday.AddDays(1)]);

        line.PaidLeaveDays.Should().Be(0);
        line.BasePay.Should().Be(400_000);                                  // 10 h x 40,000
    }

    [Fact]
    public void Other_adjustments_count_as_a_bonus_and_an_allowance_adds_to_the_allowance_column()
    {
        var e = PartTime();
        var items = new[] { Adj(AdjustmentCategory.Other, 30_000), Adj(AdjustmentCategory.Allowance, 20_000) };

        var line = PayrollCalculator.Calculate(e, [], Rules, _ => true, adjustmentItems: items);

        line.Bonus.Should().Be(30_000);
        line.Allowance.Should().Be(20_000);
        line.Adjustments.Should().Be(50_000);
        line.TotalPay.Should().Be(50_000);
    }

    // ------------------------------------------------------------------ attendance bonus
    private static readonly PayRule BonusRules = new(Guid.NewGuid(), 300_000, 25_000, 30_000, 26, 0, false, 500_000, 5, 100_000);

    private static DateTime ScheduledStart(ShiftAssignment a) => a.WorkDate.ToDateTime(a.StartTime, DateTimeKind.Utc);

    private static ShiftAssignment Arrived(Employee employee, DateOnly date, int minutesAfterStart)
    {
        var shift = new WorkShift(Guid.NewGuid(), employee.BranchId, "S", new TimeOnly(7, 0), new TimeOnly(15, 0));
        var assignment = new ShiftAssignment(Guid.NewGuid(), employee.BranchId, employee.Id, shift, date);
        var start = date.ToDateTime(new TimeOnly(7, 0), DateTimeKind.Utc);
        assignment.CheckIn(start.AddMinutes(minutesAfterStart));
        assignment.CheckOut(start.AddHours(8));
        assignment.ApproveAsRecorded(null, null, DateTime.UtcNow);
        return assignment;
    }

    private static PayrollLine WithLates(PayRule rules, params int[] minutes)
    {
        var e = FullTime(7_800_000);
        var days = Weekdays(minutes.Length);
        var records = minutes.Select((m, i) => Arrived(e, days[i], m)).ToList();
        return PayrollCalculator.Calculate(e, records, rules, _ => true, scheduledStartUtc: ScheduledStart);
    }

    [Fact]
    public void The_attendance_bonus_is_paid_in_full_when_nobody_is_late_beyond_the_grace()
    {
        var line = WithLates(BonusRules, 0, 5, 3);           // 5 minutes is inside the grace

        line.LateCount.Should().Be(0);
        line.AttendanceBonus.Should().Be(500_000);
        line.TotalIncome.Should().Be(line.BasePay + 500_000);
    }

    [Fact]
    public void Every_late_check_in_takes_a_step_off_the_attendance_bonus_and_it_never_goes_below_zero()
    {
        var some = WithLates(BonusRules, 0, 6, 30, 0);       // two late: 500,000 - 2 x 100,000
        some.LateCount.Should().Be(2);
        some.AttendanceBonus.Should().Be(300_000);

        var many = WithLates(BonusRules, 10, 10, 10, 10, 10, 10, 10);
        many.LateCount.Should().Be(7);
        many.AttendanceBonus.Should().Be(0);
        many.TotalPay.Should().Be(many.BasePay);
    }

    [Fact]
    public void A_zero_attendance_bonus_switches_it_off_and_part_time_never_gets_it()
    {
        var off = new PayRule(Guid.NewGuid(), 300_000, 25_000, 30_000, 26, 0, false, 0, 5, 100_000);
        WithLates(off, 0, 0).AttendanceBonus.Should().Be(0);

        var part = PartTime();
        var line = PayrollCalculator.Calculate(part, [Arrived(part, Monday, 0)], BonusRules, _ => true, scheduledStartUtc: ScheduledStart);
        line.AttendanceBonus.Should().Be(0);
    }

    [Fact]
    public void An_old_penalty_or_a_negative_other_adjustment_is_still_deducted_but_a_new_one_is_not_accepted()
    {
        var e = FullTime(7_800_000);
        var items = new[] { Adj(AdjustmentCategory.Penalty, -20_000), Adj(AdjustmentCategory.Other, -5_000) };

        var line = PayrollCalculator.Calculate(e, [Worked(e, Monday, 7, 15)], Rules, _ => true, adjustmentItems: items);

        line.TotalDeductions.Should().Be(25_000);
        PayrollAdjustment.SignFits(AdjustmentCategory.Penalty, -20_000).Should().BeFalse();
        PayrollAdjustment.SignFits(AdjustmentCategory.Other, -5_000).Should().BeFalse();
    }

    // ------------------------------------------------------------------ the API
    private async Task SetRulesAsync(object? extra = null)
    {
        await Admin.Put($"{Api}/pay-rules", extra ?? new
        {
            fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000,
            standardWorkingDays = 26, fullTimeAllowance = 600_000,
        }).ShouldBe(200);
    }

    [Fact]
    public async Task Pay_rules_accept_the_salary_settings_default_them_when_left_out_and_reject_bad_values()
    {
        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000 }).ShouldBe(200);
        var rules = await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules");
        rules.GetProperty("standardWorkingDays").GetInt32().Should().Be(26);
        rules.TryGetProperty("insuranceRate", out _).Should().BeFalse();
        rules.TryGetProperty("overtimeMultiplier", out _).Should().BeFalse();
        rules.GetProperty("fullTimeAllowance").GetDecimal().Should().Be(0);

        await SetRulesAsync();
        (await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules")).GetProperty("fullTimeAllowance").GetDecimal().Should().Be(600_000);

        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, standardWorkingDays = 0 }).ShouldBe(400);
        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, fullTimeAllowance = -1 }).ShouldBe(400);
    }

    [Fact]
    public async Task The_attendance_bonus_settings_default_to_off_save_keep_when_left_out_and_reject_bad_values()
    {
        object Rules(object? more = null) => more ?? new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000 };

        await Admin.Put($"{Api}/pay-rules", Rules()).ShouldBe(200);
        var rules = await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules");
        rules.GetProperty("attendanceBonus").GetDecimal().Should().Be(0);
        rules.GetProperty("attendanceLateGraceMinutes").GetInt32().Should().Be(5);
        rules.GetProperty("attendanceBonusStep").GetDecimal().Should().Be(0);

        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, attendanceBonus = 500_000, attendanceLateGraceMinutes = 10, attendanceBonusStep = 100_000 }).ShouldBe(200);
        await Admin.Put($"{Api}/pay-rules", Rules()).ShouldBe(200);                       // left out: kept
        rules = await Manager.GetFromJsonAsync<JsonElement>($"{Api}/pay-rules");
        rules.GetProperty("attendanceBonus").GetDecimal().Should().Be(500_000);
        rules.GetProperty("attendanceLateGraceMinutes").GetInt32().Should().Be(10);
        rules.GetProperty("attendanceBonusStep").GetDecimal().Should().Be(100_000);

        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, attendanceBonus = -1 }).ShouldBe(400);
        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, attendanceBonusStep = 1_000_000_000 }).ShouldBe(400);
        await Admin.Put($"{Api}/pay-rules", new { fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, attendanceLateGraceMinutes = 121 }).ShouldBe(400);
    }

    [Fact]
    public async Task An_employee_profile_carries_its_own_base_salary_or_hourly_rate()
    {
        var user = NewAccount(AicosRoles.Barista, B1, "Có lương");
        var created = await Manager.PostOk($"{Api}/employees", new { userId = user, contractType = "FullTime", baseSalary = 7_500_000 });
        created.GetProperty("baseSalary").GetDecimal().Should().Be(7_500_000);

        var updated = await (await Manager.Put($"{Api}/employees/{created.Id()}", new { fullName = "Có lương", contractType = "PartTime", hourlyRate = 28_000 })).Content.ReadFromJsonAsync<JsonElement>();
        updated.GetProperty("hourlyRate").GetDecimal().Should().Be(28_000);
        updated.GetProperty("baseSalary").ValueKind.Should().Be(JsonValueKind.Null);

        await Manager.Put($"{Api}/employees/{created.Id()}", new { fullName = "Có lương", contractType = "FullTime", baseSalary = -5 }).ShouldBe(400);
        await Manager.Put($"{Api}/employees/{created.Id()}", new { fullName = "Có lương", contractType = "PartTime", hourlyRate = 0 }).ShouldBe(400);
    }

    [Fact]
    public async Task Adjustments_with_the_wrong_sign_for_their_category_are_rejected()
    {
        var (_, employee) = await NewEmployeeAsync("Có thưởng", AicosRoles.Cashier, "FullTime");
        SetLocal(Monday.AddDays(2), 9);
        object Body(string category, decimal amount) => new { employeeId = employee, workDate = D(Monday), amount, reason = "Lý do", category };

        await Manager.Post(Adjustments, Body("Bonus", -10_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Allowance", -10_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Penalty", -10_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Other", -5_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Advance", 10_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Unknown", 10_000)).ShouldBe(400);
        await Manager.Post(Adjustments, Body("Bonus", 10_000)).ShouldBe(201);
        await Manager.Post(Adjustments, Body("Advance", -10_000)).ShouldBe(201);
        await Manager.Post(Adjustments, new { employeeId = employee, workDate = D(Monday), amount = 5_000, reason = "Cũ" }).ShouldBe(201);   // no category: Other
    }

    [Fact]
    public async Task Paid_leave_is_for_full_time_staff_unique_per_day_removable_and_locked_by_a_finalized_period()
    {
        var (_, full) = await NewEmployeeAsync("Nghỉ phép", AicosRoles.Barista, "FullTime");
        var (_, part) = await NewEmployeeAsync("Bán thời gian", AicosRoles.Barista, "PartTime");
        SetLocal(Monday.AddDays(8), 9);

        var created = await Manager.PostOk(Leave, new { employeeId = full, date = D(Monday), reason = "Phép năm" });
        created.GetProperty("employeeName").GetString().Should().Be("Nghỉ phép");
        await Manager.Post(Leave, new { employeeId = full, date = D(Monday), reason = "Trùng" }).ShouldBe(409, "payroll.paid_leave_duplicate");
        await Manager.Post(Leave, new { employeeId = part, date = D(Monday), reason = "Phép" }).ShouldBe(422, "payroll.paid_leave_full_time_only");
        await Manager.Post(Leave, new { employeeId = full, reason = "Thiếu ngày" }).ShouldBe(400);
        await Admin.Post(Leave, new { employeeId = full, date = D(Monday.AddDays(1)), reason = "Admin" }).ShouldBe(403);
        await Manager2.Post(Leave, new { employeeId = full, date = D(Monday.AddDays(1)), reason = "Chi nhánh khác" }).ShouldBe(403);

        var listed = await Manager.GetFromJsonAsync<JsonElement>($"{Leave}?from={D(Monday)}&to={D(Monday.AddDays(6))}");
        listed.GetArrayLength().Should().Be(1);

        await Manager.DeleteAsync($"{Leave}/{created.Id()}").ShouldBe(204);
        await Manager.DeleteAsync($"{Leave}/{created.Id()}").ShouldBe(404);
        (await Manager.GetFromJsonAsync<JsonElement>($"{Leave}?from={D(Monday)}&to={D(Monday.AddDays(6))}")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Finalizing_freezes_the_salary_columns_and_the_payslip_shows_them()
    {
        await SetRulesAsync();
        var shift = await NewShiftAsync("Dài", "07:00", "17:00");
        var user = NewAccount(AicosRoles.Barista, B1, "Lan Lương");
        var employee = (await Manager.PostOk($"{Api}/employees", new { userId = user, contractType = "FullTime", baseSalary = 7_800_000 })).Id();
        var assignment = await AssignAsync(employee, shift, Monday);
        SetLocal(Monday, 7);
        await Staff(user).PostOk($"{Api}/attendance/check-in", new { assignmentId = assignment });
        SetLocal(Monday, 17);
        await Staff(user).PostOk($"{Api}/attendance/check-out", new { assignmentId = assignment });
        SetLocal(Monday.AddDays(1), 9);
        await Manager.PostOk($"{Api}/attendance/approve-range", new { from = D(Monday), to = D(Monday) });
        await Manager.PostOk(Leave, new { employeeId = employee, date = D(Monday.AddDays(1)), reason = "Phép" });
        await Manager.PostOk(Adjustments, new { employeeId = employee, workDate = D(Monday), amount = 100_000, reason = "Thưởng", category = "Bonus" });
        await Manager.PostOk(Adjustments, new { employeeId = employee, workDate = D(Monday), amount = -300_000, reason = "Ứng lương", category = "Advance" });

        var draft = await Manager.GetFromJsonAsync<JsonElement>($"{Payroll}/summary?from={D(Monday)}&to={D(Monday.AddDays(6))}");
        var draftLine = draft.GetProperty("lines")[0];
        draftLine.GetProperty("paidDays").GetInt32().Should().Be(2);

        SetLocal(Monday.AddDays(7), 9);
        var period = await Manager.PostOk(Periods, new { from = D(Monday), to = D(Monday.AddDays(6)) });
        var line = period.GetProperty("lines")[0];
        line.GetProperty("paidLeaveDays").GetInt32().Should().Be(1);
        line.GetProperty("paidDays").GetInt32().Should().Be(2);
        line.GetProperty("basePay").GetDecimal().Should().Be(600_000);                  // 7,800,000 / 26 x 2
        line.GetProperty("allowance").GetDecimal().Should().Be(600_000);
        line.GetProperty("bonus").GetDecimal().Should().Be(100_000);
        line.GetProperty("advance").GetDecimal().Should().Be(300_000);
        line.GetProperty("netPay").GetDecimal().Should().Be(1_000_000);                   // 1,300,000 income - 300,000 deductions
        line.GetProperty("grossPay").GetDecimal().Should().Be(1_000_000);

        // Changing the rules afterwards does not move a finalized line.
        await Admin.Put($"{Api}/pay-rules", new
        {
            fullTimeDayRate = 300_000, partTimeHourRate = 25_000, replacementHourRate = 30_000, fullTimeAllowance = 0,
        }).ShouldBe(200);
        var again = await Manager.GetFromJsonAsync<JsonElement>($"{Periods}/{period.Id()}");
        again.GetProperty("lines")[0].GetProperty("allowance").GetDecimal().Should().Be(600_000);
        again.GetProperty("lines")[0].GetProperty("netPay").GetDecimal().Should().Be(1_000_000);

        // The days are locked: no more paid leave or adjustment inside the period.
        await Manager.Post(Leave, new { employeeId = employee, date = D(Monday.AddDays(2)), reason = "Muộn" }).ShouldBe(409, "payroll.period_locked");
        await Manager.Post(Adjustments, new { employeeId = employee, workDate = D(Monday), amount = 1_000, reason = "Muộn", category = "Bonus" }).ShouldBe(409, "payroll.period_locked");

        var slip = (await Staff(user).GetFromJsonAsync<JsonElement>($"{Payroll}/payslips/mine"))[0];
        slip.GetProperty("paidLeaveDays").GetInt32().Should().Be(1);
        slip.GetProperty("allowance").GetDecimal().Should().Be(600_000);
        slip.GetProperty("bonus").GetDecimal().Should().Be(100_000);
        slip.GetProperty("advance").GetDecimal().Should().Be(300_000);
    }
}
