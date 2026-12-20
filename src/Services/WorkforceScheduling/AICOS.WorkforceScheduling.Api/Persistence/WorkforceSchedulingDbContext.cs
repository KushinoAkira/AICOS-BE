using AICOS.BuildingBlocks.Persistence;
using AICOS.WorkforceScheduling.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AICOS.WorkforceScheduling.Api.Persistence;

public sealed class WorkforceSchedulingDbContext(DbContextOptions<WorkforceSchedulingDbContext> options) : AicosDbContext(options)
{
    protected override string Schema => WorkforceSchedulingService.Info.Schema;

    public DbSet<Employee> Employees => Set<Employee>();

    public DbSet<WorkShift> WorkShifts => Set<WorkShift>();

    public DbSet<ShiftAssignment> ShiftAssignments => Set<ShiftAssignment>();

    public DbSet<ReplacementShift> ReplacementShifts => Set<ReplacementShift>();

    public DbSet<ReplacementApplication> ReplacementApplications => Set<ReplacementApplication>();

    public DbSet<StaffSupportRequest> StaffSupportRequests => Set<StaffSupportRequest>();

    public DbSet<StaffSupportAssignment> StaffSupportAssignments => Set<StaffSupportAssignment>();

    public DbSet<PayRule> PayRules => Set<PayRule>();

    public DbSet<CashClosing> CashClosings => Set<CashClosing>();

    public DbSet<CashTransaction> CashTransactions => Set<CashTransaction>();

    public DbSet<PayrollAdjustment> PayrollAdjustments => Set<PayrollAdjustment>();

    public DbSet<PaidLeaveDay> PaidLeaveDays => Set<PaidLeaveDay>();

    public DbSet<LeaveRequest> LeaveRequests => Set<LeaveRequest>();

    public DbSet<PayrollPeriod> PayrollPeriods => Set<PayrollPeriod>();

    public DbSet<PayrollPeriodLine> PayrollPeriodLines => Set<PayrollPeriodLine>();
}

internal sealed class EmployeeConfiguration : IEntityTypeConfiguration<Employee>
{
    public void Configure(EntityTypeBuilder<Employee> builder)
    {
        builder.ToTable("employees");
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.FullName).HasMaxLength(255).IsRequired();
        builder.Property(e => e.Role).HasMaxLength(20).IsRequired();
        builder.Property(e => e.Position).HasMaxLength(50);
        builder.Property(e => e.ContractType).HasConversion<string>().HasMaxLength(10);
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.BankName).HasMaxLength(Employee.BankNameMaxLength);
        builder.Property(e => e.BankAccountNumber).HasMaxLength(Employee.BankAccountNumberMaxLength);
        builder.Property(e => e.BankAccountName).HasMaxLength(Employee.BankAccountNameMaxLength);
        builder.Property(e => e.MonthlySalary).HasPrecision(14, 2);
        builder.Property(e => e.BaseSalary).HasPrecision(14, 2);
        builder.Property(e => e.HourlyRate).HasPrecision(14, 2);
        builder.Ignore(e => e.IsManager);
        builder.Ignore(e => e.HasBankAccount);
        builder.HasIndex(e => e.UserId).IsUnique();
        builder.HasIndex(e => new { e.TenantId, e.BranchId });
    }
}

internal sealed class WorkShiftConfiguration : IEntityTypeConfiguration<WorkShift>
{
    public void Configure(EntityTypeBuilder<WorkShift> builder)
    {
        builder.ToTable("work_shifts");
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Name).HasMaxLength(50).IsRequired();
        builder.Ignore(s => s.Hours);
        // A deleted template frees its name for a new one.
        builder.HasIndex(s => new { s.BranchId, s.Name }).IsUnique().HasFilter("deleted_at_utc IS NULL");
        builder.HasIndex(s => s.TenantId);
    }
}

internal sealed class ShiftAssignmentConfiguration : IEntityTypeConfiguration<ShiftAssignment>
{
    public void Configure(EntityTypeBuilder<ShiftAssignment> builder)
    {
        builder.ToTable("employee_shifts");
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.ReviewStatus).HasConversion<string>().HasMaxLength(20);
        builder.Property(a => a.DeclineReason).HasMaxLength(500);
        builder.Property(a => a.ReviewNote).HasMaxLength(500);
        builder.Property(a => a.ManagerStatus).HasMaxLength(30);
        builder.Property(a => a.ManagerNote).HasMaxLength(500);
        builder.Ignore(a => a.Hours);
        builder.Ignore(a => a.EffectiveCheckInUtc);
        builder.Ignore(a => a.EffectiveCheckOutUtc);
        builder.Ignore(a => a.WorkedHours);
        builder.Ignore(a => a.CountsForPayroll);
        builder.HasOne<Employee>().WithMany().HasForeignKey(a => a.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<WorkShift>().WithMany().HasForeignKey(a => a.WorkShiftId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(a => new { a.EmployeeId, a.WorkDate });
        builder.HasIndex(a => new { a.BranchId, a.WorkDate });
        builder.HasIndex(a => a.TenantId);
    }
}

internal sealed class ReplacementShiftConfiguration : IEntityTypeConfiguration<ReplacementShift>
{
    public void Configure(EntityTypeBuilder<ReplacementShift> builder)
    {
        builder.ToTable("replacement_shifts");
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Reason).HasMaxLength(500).IsRequired();
        builder.Property(r => r.ManagerNote).HasMaxLength(500);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(r => r.Hours);
        builder.HasIndex(r => new { r.BranchId, r.Status });
        builder.HasIndex(r => r.TenantId);
    }
}

internal sealed class ReplacementApplicationConfiguration : IEntityTypeConfiguration<ReplacementApplication>
{
    public void Configure(EntityTypeBuilder<ReplacementApplication> builder)
    {
        builder.ToTable("replacement_applications");
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Note).HasMaxLength(500);
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<ReplacementShift>().WithMany().HasForeignKey(a => a.ReplacementShiftId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Employee>().WithMany().HasForeignKey(a => a.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(a => new { a.ReplacementShiftId, a.EmployeeId });
    }
}

internal sealed class StaffSupportRequestConfiguration : IEntityTypeConfiguration<StaffSupportRequest>
{
    public void Configure(EntityTypeBuilder<StaffSupportRequest> builder)
    {
        builder.ToTable("staff_support_requests", t =>
        {
            t.HasCheckConstraint("ck_staff_support_requests_headcount", "headcount BETWEEN 1 AND 20");
        });
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Reason).HasMaxLength(StaffSupportRequest.ReasonMaxLength).IsRequired();
        builder.Property(r => r.ShiftName).HasMaxLength(50).IsRequired();
        builder.Property(r => r.Role).HasMaxLength(20);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<WorkShift>().WithMany().HasForeignKey(r => r.WorkShiftId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => new { r.TenantId, r.BranchId, r.Status });
        builder.HasIndex(r => new { r.BranchId, r.WorkDate });
    }
}

internal sealed class StaffSupportAssignmentConfiguration : IEntityTypeConfiguration<StaffSupportAssignment>
{
    public void Configure(EntityTypeBuilder<StaffSupportAssignment> builder)
    {
        builder.ToTable("staff_support_assignments");
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<StaffSupportRequest>().WithMany().HasForeignKey(a => a.RequestId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Employee>().WithMany().HasForeignKey(a => a.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ShiftAssignment>().WithMany().HasForeignKey(a => a.ShiftAssignmentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(a => new { a.RequestId, a.EmployeeId }).IsUnique().HasFilter("status = 'Assigned'");
        builder.HasIndex(a => a.OfferingBranchId);
    }
}

internal sealed class PayRuleConfiguration : IEntityTypeConfiguration<PayRule>
{
    public void Configure(EntityTypeBuilder<PayRule> builder)
    {
        builder.ToTable("pay_rules", t =>
        {
            t.HasCheckConstraint("ck_pay_rules_rates_positive", "full_time_day_rate > 0 AND part_time_hour_rate > 0 AND replacement_hour_rate > 0");
            t.HasCheckConstraint("ck_pay_rules_overtime_range", "overtime_after_hours BETWEEN 1 AND 24 AND overtime_multiplier BETWEEN 1 AND 5");
            t.HasCheckConstraint(
                "ck_pay_rules_salary_range",
                "standard_working_days BETWEEN 1 AND 31 AND sunday_overtime_multiplier BETWEEN 1 AND 5 AND insurance_rate BETWEEN 0 AND 0.5 AND full_time_allowance >= 0");
        });
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.FullTimeDayRate).HasPrecision(14, 2);
        builder.Property(r => r.PartTimeHourRate).HasPrecision(14, 2);
        builder.Property(r => r.ReplacementHourRate).HasPrecision(14, 2);
        builder.Property(r => r.OvertimeAfterHours).HasPrecision(5, 2);
        builder.Property(r => r.OvertimeMultiplier).HasPrecision(5, 2);
        builder.Property(r => r.StandardWorkingDays).HasDefaultValue(PayRule.DefaultStandardWorkingDays);
        builder.Property(r => r.SundayOvertimeMultiplier).HasPrecision(5, 2).HasDefaultValue(PayRule.DefaultSundayOvertimeMultiplier);
        builder.Property(r => r.InsuranceEnabled).HasDefaultValue(true);
        builder.Property(r => r.InsuranceRate).HasPrecision(6, 4).HasDefaultValue(PayRule.DefaultInsuranceRate);
        builder.Property(r => r.FullTimeAllowance).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(r => r.AllowanceProrated).HasDefaultValue(false);
        builder.HasIndex(r => r.TenantId).IsUnique();
    }
}

internal sealed class CashClosingConfiguration : IEntityTypeConfiguration<CashClosing>
{
    public void Configure(EntityTypeBuilder<CashClosing> builder)
    {
        builder.ToTable("cash_closings");
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.ExpectedAmount).HasPrecision(14, 2);
        builder.Property(c => c.CountedAmount).HasPrecision(14, 2);
        builder.Property(c => c.OpeningAmount).HasPrecision(14, 2);
        builder.HasIndex(c => new { c.TenantId, c.BranchId, c.SubmittedAtUtc });
        builder.Property(c => c.Difference).HasPrecision(14, 2);
        builder.Property(c => c.CashierNote).HasMaxLength(500);
        builder.Property(c => c.ManagerNote).HasMaxLength(500);
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<ShiftAssignment>().WithMany().HasForeignKey(c => c.AssignmentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(c => c.AssignmentId).IsUnique();
        builder.HasIndex(c => new { c.TenantId, c.BranchId, c.Status });
    }
}

internal sealed class CashTransactionConfiguration : IEntityTypeConfiguration<CashTransaction>
{
    public void Configure(EntityTypeBuilder<CashTransaction> builder)
    {
        builder.ToTable("cash_transactions");
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Amount).HasPrecision(14, 2);
        builder.HasIndex(t => t.SourceEventId).IsUnique();
        builder.HasIndex(t => new { t.CashierUserId, t.OccurredAtUtc });
        builder.HasIndex(t => new { t.TenantId, t.BranchId, t.OccurredAtUtc });
    }
}

internal sealed class PayrollAdjustmentConfiguration : IEntityTypeConfiguration<PayrollAdjustment>
{
    public void Configure(EntityTypeBuilder<PayrollAdjustment> builder)
    {
        builder.ToTable("payroll_adjustments", t =>
        {
            t.HasCheckConstraint("ck_payroll_adjustments_amount_not_zero", "amount <> 0");
        });
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();
        builder.Property(a => a.Amount).HasPrecision(14, 0);
        builder.Property(a => a.Reason).HasMaxLength(PayrollAdjustment.ReasonMaxLength).IsRequired();
        builder.Property(a => a.Category).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AdjustmentCategory.Other);
        builder.HasIndex(a => new { a.TenantId, a.BranchId, a.WorkDate });
        builder.HasIndex(a => new { a.EmployeeId, a.WorkDate });
    }
}

internal sealed class PaidLeaveDayConfiguration : IEntityTypeConfiguration<PaidLeaveDay>
{
    public void Configure(EntityTypeBuilder<PaidLeaveDay> builder)
    {
        builder.ToTable("paid_leave_days");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).ValueGeneratedNever();
        builder.Property(d => d.Reason).HasMaxLength(PaidLeaveDay.ReasonMaxLength).IsRequired();
        builder.HasOne<Employee>().WithMany().HasForeignKey(d => d.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(d => new { d.EmployeeId, d.Date }).IsUnique();
        builder.HasIndex(d => new { d.TenantId, d.BranchId, d.Date });
    }
}

internal sealed class LeaveRequestConfiguration : IEntityTypeConfiguration<LeaveRequest>
{
    public void Configure(EntityTypeBuilder<LeaveRequest> builder)
    {
        builder.ToTable("leave_requests");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.Reason).HasMaxLength(LeaveRequest.ReasonMaxLength).IsRequired();
        builder.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.ReviewNote).HasMaxLength(LeaveRequest.ReasonMaxLength);
        builder.HasOne<Employee>().WithMany().HasForeignKey(l => l.EmployeeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(l => new { l.EmployeeId, l.Date });
        builder.HasIndex(l => new { l.TenantId, l.BranchId, l.Status });
    }
}

internal sealed class PayrollPeriodConfiguration : IEntityTypeConfiguration<PayrollPeriod>
{
    public void Configure(EntityTypeBuilder<PayrollPeriod> builder)
    {
        builder.ToTable("payroll_periods", t =>
        {
            t.HasCheckConstraint("ck_payroll_periods_range", "\"from\" <= \"to\"");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(p => p.Kind).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(p => p.ReopenReason).HasMaxLength(PayrollPeriod.ReasonMaxLength);
        builder.Ignore(p => p.Locks);
        builder.Ignore(p => p.TotalNet);
        builder.HasMany(p => p.Lines).WithOne().HasForeignKey(l => l.PeriodId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(p => p.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(p => new { p.TenantId, p.BranchId, p.From, p.To });
    }
}

internal sealed class PayrollPeriodLineConfiguration : IEntityTypeConfiguration<PayrollPeriodLine>
{
    public void Configure(EntityTypeBuilder<PayrollPeriodLine> builder)
    {
        builder.ToTable("payroll_period_lines", t =>
        {
            t.HasCheckConstraint("ck_payroll_period_lines_net", "net_pay >= 0");
        });
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Id).ValueGeneratedNever();
        builder.Property(l => l.EmployeeName).HasMaxLength(255).IsRequired();
        builder.Property(l => l.ContractType).HasConversion<string>().HasMaxLength(10);
        builder.Property(l => l.BasePay).HasPrecision(14, 0);
        builder.Property(l => l.OvertimePay).HasPrecision(14, 0);
        builder.Property(l => l.ReplacementPay).HasPrecision(14, 0);
        builder.Property(l => l.Adjustments).HasPrecision(14, 0);
        builder.Property(l => l.GrossPay).HasPrecision(14, 0);
        builder.Property(l => l.Allowance).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(l => l.Bonus).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(l => l.InsuranceDeduction).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(l => l.Penalty).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(l => l.Advance).HasPrecision(14, 0).HasDefaultValue(0m);
        builder.Property(l => l.NetPay).HasPrecision(14, 0);
        builder.Property(l => l.BankName).HasMaxLength(Employee.BankNameMaxLength);
        builder.Property(l => l.BankAccountNumber).HasMaxLength(Employee.BankAccountNumberMaxLength);
        builder.Property(l => l.BankAccountName).HasMaxLength(Employee.BankAccountNameMaxLength);
        builder.Property(l => l.PayoutMethod).HasConversion<string>().HasMaxLength(20);
        builder.Property(l => l.PayoutReference).HasMaxLength(PayrollPeriodLine.ReferenceMaxLength);
        builder.Ignore(l => l.HasBankAccount);
        builder.Ignore(l => l.IsPaid);
        builder.Ignore(l => l.IsSettled);
        builder.HasIndex(l => new { l.PeriodId, l.EmployeeId }).IsUnique();
        builder.HasIndex(l => l.EmployeeId);
    }
}
