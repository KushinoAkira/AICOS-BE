using AICOS.BuildingBlocks.Domain;
using AICOS.BuildingBlocks.Exceptions;

namespace AICOS.WorkforceScheduling.Api.Domain;

/// <summary>BR-53: full-time staff are paid by the working day, part-time staff by the working hour.</summary>
public enum ContractType
{
    FullTime,
    PartTime,
}

public enum EmployeeStatus
{
    Active,
    Inactive,
}

/// <summary>
/// HR profile of a Barista or Cashier in one branch (UC-27). <see cref="UserId"/> is the login account in Identity Service
/// (no FK across services); a token sub claim finds the employee for check-in and "my shifts". The contract type decides
/// how pay is calculated; the rates come from the brand pay rules (UC-19).
/// </summary>
public sealed class Employee : AuditableEntity<Guid>, IBranchScoped
{
    private Employee()
    {
    }

    public Employee(Guid tenantId, Guid branchId, Guid userId, string fullName, string role, string? position, DateOnly? hireDate, ContractType contractType)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        UserId = userId;
        Role = role;
        Status = EmployeeStatus.Active;
        Update(fullName, position, hireDate, contractType);
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid UserId { get; private set; }

    public string FullName { get; private set; } = string.Empty;

    /// <summary>The role of the login account when the profile was created: Barista or Cashier, or BranchManager for a manager the brand admin pays a monthly salary.</summary>
    public string Role { get; private set; } = string.Empty;

    public string? Position { get; private set; }

    public DateOnly? HireDate { get; private set; }

    public ContractType ContractType { get; private set; }

    public EmployeeStatus Status { get; private set; }

    public void Update(string fullName, string? position, DateOnly? hireDate, ContractType contractType)
    {
        FullName = fullName.Trim();
        Position = string.IsNullOrWhiteSpace(position) ? null : position.Trim();
        HireDate = hireDate;
        ContractType = contractType;
    }

    public void ChangeStatus(EmployeeStatus status) => Status = status;

    public const decimal MonthlySalaryMax = 1_000_000_000m;

    /// <summary>The fixed monthly salary of a branch manager, set by the brand admin. Null for baristas and cashiers, who are paid by their shifts.</summary>
    public decimal? MonthlySalary { get; private set; }

    public bool IsManager => Role == "BranchManager";

    public const decimal BaseSalaryMax = 1_000_000_000m;
    public const decimal HourlyRateMax = 10_000_000m;

    /// <summary>Monthly base salary of a full-time employee. Null: the brand-wide day rate of the pay rules applies.</summary>
    public decimal? BaseSalary { get; private set; }

    /// <summary>Hourly rate of a part-time employee. Null: the brand-wide hourly rate of the pay rules applies.</summary>
    public decimal? HourlyRate { get; private set; }

    public void SetPay(decimal? baseSalary, decimal? hourlyRate)
    {
        BaseSalary = baseSalary;
        HourlyRate = hourlyRate;
    }

    public void SetMonthlySalary(decimal amount) => MonthlySalary = amount;

    public const int BankNameMaxLength = 50;
    public const int BankAccountNumberMaxLength = 30;
    public const int BankAccountNameMaxLength = 100;

    /// <summary>Where the salary is transferred: the bank (short name or code, e.g. "VCB"), the account number and the name on the account.</summary>
    public string? BankName { get; private set; }

    public string? BankAccountNumber { get; private set; }

    public string? BankAccountName { get; private set; }

    public bool HasBankAccount => BankName is not null && BankAccountNumber is not null && BankAccountName is not null;

    /// <summary>Sets the salary account, or clears it when every part is null.</summary>
    public void SetBankAccount(string? bankName, string? accountNumber, string? accountName)
    {
        BankName = string.IsNullOrWhiteSpace(bankName) ? null : bankName.Trim();
        BankAccountNumber = string.IsNullOrWhiteSpace(accountNumber) ? null : accountNumber.Trim();
        BankAccountName = string.IsNullOrWhiteSpace(accountName) ? null : accountName.Trim().ToUpperInvariant();
    }
}

/// <summary>Shift template of a branch, e.g. "Ca sáng" 06:00-12:00. No overnight shifts: end is after start.</summary>
public sealed class WorkShift : AuditableEntity<Guid>, IBranchScoped
{
    private WorkShift()
    {
    }

    public WorkShift(Guid tenantId, Guid branchId, string name, TimeOnly startTime, TimeOnly endTime)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        IsActive = true;
        Update(name, startTime, endTime);
    }

    /// <summary>How many baristas this shift needs. 0 means no target.</summary>
    public int BaristasNeeded { get; private set; }

    /// <summary>How many cashiers this shift needs. 0 means no target.</summary>
    public int CashiersNeeded { get; private set; }

    public void SetHeadcount(int baristas, int cashiers)
    {
        BaristasNeeded = baristas;
        CashiersNeeded = cashiers;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }

    public bool IsActive { get; private set; }

    public double Hours => (EndTime - StartTime).TotalHours;

    public void Update(string name, TimeOnly startTime, TimeOnly endTime)
    {
        Name = name.Trim();
        StartTime = startTime;
        EndTime = endTime;
    }

    public void SetActive(bool isActive) => IsActive = isActive;

    /// <summary>Set when the manager deleted a template that past shifts still point to: it is hidden but kept for attendance and payroll.</summary>
    public DateTime? DeletedAtUtc { get; private set; }

    public void MarkDeleted(DateTime now)
    {
        IsActive = false;
        DeletedAtUtc = now;
    }
}

public enum AssignmentStatus
{
    /// <summary>Manager assigned it; waiting for the employee to confirm.</summary>
    Assigned,
    Confirmed,
    Declined,

    /// <summary>An approved replacement employee works this shift instead (UC-30). The original is not paid for it.</summary>
    Replaced,

    /// <summary>The employee registered for this shift themselves; it waits for the Branch Manager to approve (becomes Confirmed) or reject.</summary>
    Requested,

    /// <summary>The Branch Manager rejected the employee's registration.</summary>
    Rejected,
}

public enum AttendanceReviewStatus
{
    /// <summary>Recorded by the employee, not yet reviewed by the Branch Manager. Not used for payroll (BR-54).</summary>
    Unreviewed,

    /// <summary>The Branch Manager approved it (as recorded, corrected, or as an absence). Payroll uses it.</summary>
    Approved,
}

/// <summary>
/// One employee working one shift on one date. Shift times are copied at assignment time so later edits of the template do
/// not rewrite history. Check-in/out is recorded here (UC-48); the Branch Manager reviews it (UC-29) before payroll uses it.
/// </summary>
public sealed class ShiftAssignment : AuditableEntity<Guid>, IBranchScoped
{
    public static readonly IReadOnlyList<AssignmentStatus> ActiveStatuses = [AssignmentStatus.Assigned, AssignmentStatus.Confirmed];

    private ShiftAssignment()
    {
    }

    /// <summary>A shift the employee registered for themselves: it only counts once the Branch Manager approves it.</summary>
    public static ShiftAssignment Register(Guid tenantId, Guid branchId, Guid employeeId, WorkShift shift, DateOnly workDate)
    {
        var assignment = new ShiftAssignment(tenantId, branchId, employeeId, shift, workDate)
        {
            Status = AssignmentStatus.Requested,
        };
        return assignment;
    }

    public ShiftAssignment(Guid tenantId, Guid branchId, Guid employeeId, WorkShift shift, DateOnly workDate)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        EmployeeId = employeeId;
        WorkShiftId = shift.Id;
        WorkDate = workDate;
        StartTime = shift.StartTime;
        EndTime = shift.EndTime;
        Status = AssignmentStatus.Assigned;
    }

    /// <summary>The shift of an approved replacement: the volunteer already agreed, so it starts confirmed.</summary>
    public ShiftAssignment(Guid tenantId, Guid branchId, Guid employeeId, Guid? workShiftId, DateOnly workDate, TimeOnly start, TimeOnly end, Guid replacementShiftId)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        EmployeeId = employeeId;
        WorkShiftId = workShiftId;
        WorkDate = workDate;
        StartTime = start;
        EndTime = end;
        Status = AssignmentStatus.Confirmed;
        IsReplacement = true;
        ReplacementShiftId = replacementShiftId;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid EmployeeId { get; private set; }

    /// <summary>Null for a replacement shift that was opened without a template.</summary>
    public Guid? WorkShiftId { get; private set; }

    public DateOnly WorkDate { get; private set; }

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }

    public AssignmentStatus Status { get; private set; }

    public string? DeclineReason { get; private set; }

    /// <summary>BR-52: working a replacement shift never changes the employment type; it is only paid at the replacement rate.</summary>
    public bool IsReplacement { get; private set; }

    public Guid? ReplacementShiftId { get; private set; }

    public DateTime? CheckInAtUtc { get; private set; }

    public DateTime? CheckOutAtUtc { get; private set; }

    public AttendanceReviewStatus ReviewStatus { get; private set; }

    /// <summary>The Branch Manager recorded that the employee did not work this shift. Approved, with zero hours.</summary>
    public bool IsAbsent { get; private set; }

    public DateTime? AdjustedCheckInAtUtc { get; private set; }

    public DateTime? AdjustedCheckOutAtUtc { get; private set; }

    public string? ReviewNote { get; private set; }

    public Guid? ReviewedBy { get; private set; }

    public DateTime? ReviewedAtUtc { get; private set; }

    public double Hours => (EndTime - StartTime).TotalHours;

    public DateTime? EffectiveCheckInUtc => AdjustedCheckInAtUtc ?? CheckInAtUtc;

    public DateTime? EffectiveCheckOutUtc => AdjustedCheckOutAtUtc ?? CheckOutAtUtc;

    /// <summary>Hours actually worked according to the effective attendance times. Zero for absences and unfinished records.</summary>
    public double WorkedHours =>
        IsAbsent || EffectiveCheckInUtc is null || EffectiveCheckOutUtc is null
            ? 0
            : Math.Round(Math.Max(0, (EffectiveCheckOutUtc.Value - EffectiveCheckInUtc.Value).TotalHours), 2);

    /// <summary>Only an approved record of a shift that was really assigned counts for payroll (BR-54).</summary>
    public bool CountsForPayroll => ReviewStatus == AttendanceReviewStatus.Approved && Status is AssignmentStatus.Assigned or AssignmentStatus.Confirmed;

    public bool Overlaps(TimeOnly start, TimeOnly end) => StartTime < end && start < EndTime;

    public void Confirm()
    {
        EnsureStatus(AssignmentStatus.Assigned, "confirmed");
        Status = AssignmentStatus.Confirmed;
    }

    /// <summary>The Branch Manager accepts the employee's registration: the shift is now confirmed.</summary>
    public void ApproveRegistration()
    {
        EnsureStatus(AssignmentStatus.Requested, "approved");
        Status = AssignmentStatus.Confirmed;
    }

    public void RejectRegistration(string? reason)
    {
        EnsureStatus(AssignmentStatus.Requested, "rejected");
        Status = AssignmentStatus.Rejected;
        DeclineReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
    }

    /// <summary>The Branch Manager moves the shift to another template or date (times are copied from the template again).</summary>
    public void Reschedule(WorkShift shift, DateOnly workDate)
    {
        if (CheckInAtUtc is not null || ReviewStatus == AttendanceReviewStatus.Approved
            || Status is AssignmentStatus.Declined or AssignmentStatus.Replaced or AssignmentStatus.Rejected)
        {
            throw new BusinessRuleException("shift.invalid_status", "This shift can no longer be edited.");
        }

        WorkShiftId = shift.Id;
        BranchId = shift.BranchId;
        WorkDate = workDate;
        StartTime = shift.StartTime;
        EndTime = shift.EndTime;
    }

    public void Decline(string reason)
    {
        if (Status == AssignmentStatus.Declined || Status == AssignmentStatus.Replaced || CheckInAtUtc is not null)
        {
            throw new BusinessRuleException("shift.invalid_status", "This shift can no longer be declined.");
        }

        Status = AssignmentStatus.Declined;
        DeclineReason = reason.Trim();
    }

    public void MarkReplaced() => Status = AssignmentStatus.Replaced;

    public void CheckIn(DateTime nowUtc) => CheckInAtUtc = nowUtc;

    public void CheckOut(DateTime nowUtc) => CheckOutAtUtc = nowUtc;

    /// <summary>Approve the attendance as recorded. It needs both times (or an absence): otherwise it is corrected instead.</summary>
    public void ApproveAsRecorded(Guid? managerId, string? note, DateTime nowUtc)
    {
        if (!IsAbsent && (EffectiveCheckInUtc is null || EffectiveCheckOutUtc is null))
        {
            throw new BusinessRuleException(
                "attendance.incomplete", "The record has no check-in or check-out. Correct the times or mark the employee absent first.");
        }

        Review(managerId, note, nowUtc);
    }

    /// <summary>Correct the times (a forgotten check-out, a wrong tap) and approve the corrected record in one step.</summary>
    public void Adjust(DateTime? checkInUtc, DateTime? checkOutUtc, string reason, Guid? managerId, DateTime nowUtc)
    {
        AdjustedCheckInAtUtc = checkInUtc ?? AdjustedCheckInAtUtc;
        AdjustedCheckOutAtUtc = checkOutUtc ?? AdjustedCheckOutAtUtc;
        IsAbsent = false;

        if (EffectiveCheckInUtc is null || EffectiveCheckOutUtc is null || EffectiveCheckOutUtc <= EffectiveCheckInUtc)
        {
            throw new BusinessRuleException("attendance.invalid_times", "After the correction the record needs a check-in and a later check-out.");
        }

        Review(managerId, reason, nowUtc);
    }

    /// <summary>Statuses a manager may set by hand. Absences change pay (like Ghi vắng); the others only label the record.</summary>
    public static readonly string[] ManagerStatuses = ["Late", "LeftEarly", "ExcusedAbsence", "UnexcusedAbsence", "Other"];

    private static bool IsAbsenceStatus(string? status) => status is "ExcusedAbsence" or "UnexcusedAbsence";

    /// <summary>What the manager set by hand over the automatic status, or null when the record follows check-in and check-out.</summary>
    public string? ManagerStatus { get; private set; }

    /// <summary>The manager's note about this shift (left early for a reason, swapped informally...).</summary>
    public string? ManagerNote { get; private set; }

    /// <summary>
    /// Sets or clears the manager's status. An absence status records the absence (no pay) and needs a shift without check-in.
    /// Clearing an absence the manager set this way puts the record back to automatic and unreviewed.
    /// </summary>
    public void SetManagerStatus(string? status, string? note, Guid? managerId, DateTime nowUtc)
    {
        var wasAbsenceStatus = IsAbsenceStatus(ManagerStatus);
        ManagerNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (string.IsNullOrWhiteSpace(status))
        {
            ManagerStatus = null;
            if (wasAbsenceStatus && IsAbsent)
            {
                IsAbsent = false;
                ReviewStatus = AttendanceReviewStatus.Unreviewed;
                ReviewNote = null;
                ReviewedBy = null;
                ReviewedAtUtc = null;
            }

            return;
        }

        if (IsAbsenceStatus(status))
        {
            if (EffectiveCheckInUtc is not null)
            {
                throw new BusinessRuleException("attendance.checked_in", "The employee checked in for this shift; adjust the times instead of recording an absence.");
            }

            MarkAbsent(ManagerNote ?? (status == "ExcusedAbsence" ? "Vắng có phép" : "Vắng không phép"), managerId, nowUtc);
        }
        else if (wasAbsenceStatus && IsAbsent)
        {
            IsAbsent = false;
            ReviewStatus = AttendanceReviewStatus.Unreviewed;
        }

        ManagerStatus = status;
    }

    public void MarkAbsent(string reason, Guid? managerId, DateTime nowUtc)
    {
        IsAbsent = true;
        AdjustedCheckInAtUtc = null;
        AdjustedCheckOutAtUtc = null;
        Review(managerId, reason, nowUtc);
    }

    private void Review(Guid? managerId, string? note, DateTime nowUtc)
    {
        ReviewStatus = AttendanceReviewStatus.Approved;
        ReviewNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        ReviewedBy = managerId;
        ReviewedAtUtc = nowUtc;
    }

    private void EnsureStatus(AssignmentStatus expected, string action)
    {
        if (Status != expected)
        {
            throw new BusinessRuleException("shift.invalid_status", $"A shift in status {Status} cannot be {action}.");
        }
    }
}

public enum ReplacementStatus
{
    /// <summary>Waiting for volunteers and for the Branch Manager to pick one.</summary>
    Open,

    /// <summary>A replacement was approved; the shift has an assignment now.</summary>
    Filled,

    Cancelled,
}

public enum ApplicationStatus
{
    Pending,
    Approved,
    Rejected,
    Withdrawn,
}

/// <summary>
/// A shift that needs somebody to work it instead of the person it was assigned to (UC-30). The Branch Manager opens it, staff of
/// the branch register (UC-31), and the replacement only takes effect when the Branch Manager approves it (BR-51).
/// </summary>
public sealed class ReplacementShift : AuditableEntity<Guid>, IBranchScoped
{
    private ReplacementShift()
    {
    }

    public ReplacementShift(
        Guid tenantId, Guid branchId, Guid? workShiftId, DateOnly workDate, TimeOnly start, TimeOnly end, Guid? originalAssignmentId, string reason)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        WorkShiftId = workShiftId;
        WorkDate = workDate;
        StartTime = start;
        EndTime = end;
        OriginalAssignmentId = originalAssignmentId;
        Reason = reason.Trim();
        Status = ReplacementStatus.Open;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid? WorkShiftId { get; private set; }

    public DateOnly WorkDate { get; private set; }

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }

    /// <summary>The assignment being replaced, when the shift was opened from one. Null for an extra shift nobody was assigned to.</summary>
    public Guid? OriginalAssignmentId { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    public ReplacementStatus Status { get; private set; }

    public Guid? ApprovedEmployeeId { get; private set; }

    public Guid? ApprovedAssignmentId { get; private set; }

    public string? ManagerNote { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public DateTime? DecidedAtUtc { get; private set; }

    public double Hours => (EndTime - StartTime).TotalHours;

    public void Fill(Guid employeeId, Guid assignmentId, string? note, Guid? managerId, DateTime nowUtc)
    {
        EnsureOpen();
        Status = ReplacementStatus.Filled;
        ApprovedEmployeeId = employeeId;
        ApprovedAssignmentId = assignmentId;
        Decide(note, managerId, nowUtc);
    }

    public void Cancel(string? note, Guid? managerId, DateTime nowUtc)
    {
        EnsureOpen();
        Status = ReplacementStatus.Cancelled;
        Decide(note, managerId, nowUtc);
    }

    private void Decide(string? note, Guid? managerId, DateTime nowUtc)
    {
        ManagerNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        DecidedBy = managerId;
        DecidedAtUtc = nowUtc;
    }

    private void EnsureOpen()
    {
        if (Status != ReplacementStatus.Open)
        {
            throw new BusinessRuleException("replacement.not_open", $"A replacement shift in status {Status} can no longer be changed.");
        }
    }
}

/// <summary>An employee volunteering to work a replacement shift (UC-31).</summary>
public sealed class ReplacementApplication : AuditableEntity<Guid>
{
    private ReplacementApplication()
    {
    }

    public ReplacementApplication(Guid replacementShiftId, Guid employeeId, string? note)
    {
        Id = Guid.NewGuid();
        ReplacementShiftId = replacementShiftId;
        EmployeeId = employeeId;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        Status = ApplicationStatus.Pending;
    }

    public Guid ReplacementShiftId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public string? Note { get; private set; }

    public ApplicationStatus Status { get; private set; }

    public void Approve() => Status = ApplicationStatus.Approved;

    public void Reject() => Status = ApplicationStatus.Rejected;

    public void Withdraw()
    {
        if (Status != ApplicationStatus.Pending)
        {
            throw new BusinessRuleException("replacement.application_closed", $"An application in status {Status} cannot be withdrawn.");
        }

        Status = ApplicationStatus.Withdrawn;
    }
}

public enum StaffSupportStatus
{
    /// <summary>The branch still needs people.</summary>
    Open,

    /// <summary>Enough people were assigned.</summary>
    Filled,

    Cancelled,
}

public enum StaffSupportAssignmentStatus
{
    Assigned,
    Withdrawn,
}

/// <summary>
/// A branch that is short of people for a peak asks the other branches for a number of staff (not a same-branch replacement).
/// The home branch of each employee stays on <see cref="Employee.BranchId"/>. The shift they work sits on the requesting branch.
/// </summary>
public sealed class StaffSupportRequest : AuditableEntity<Guid>, IBranchScoped
{
    public const int ReasonMaxLength = 500;
    public const int MaxHeadcount = 20;

    private StaffSupportRequest()
    {
    }

    public StaffSupportRequest(Guid tenantId, Guid branchId, WorkShift shift, DateOnly workDate, int headcount, string reason, string role)
    {
        if (headcount < 1 || headcount > MaxHeadcount)
        {
            throw new BusinessRuleException("support.headcount", $"Ask for between 1 and {MaxHeadcount} people.");
        }

        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        WorkShiftId = shift.Id;
        WorkDate = workDate;
        StartTime = shift.StartTime;
        EndTime = shift.EndTime;
        ShiftName = shift.Name;
        Headcount = headcount;
        Reason = reason.Trim();
        Role = role;
        Status = StaffSupportStatus.Open;
    }

    public Guid TenantId { get; private set; }

    /// <summary>The branch that needs the extra people.</summary>
    public Guid BranchId { get; private set; }

    public Guid WorkShiftId { get; private set; }

    public DateOnly WorkDate { get; private set; }

    public TimeOnly StartTime { get; private set; }

    public TimeOnly EndTime { get; private set; }

    public string ShiftName { get; private set; } = string.Empty;

    public int Headcount { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    /// <summary>The role the branch is short of (Barista or Cashier). Empty on requests made before roles were asked for: those take either.</summary>
    public string? Role { get; private set; }

    public StaffSupportStatus Status { get; private set; }

    public void MarkFilled()
    {
        if (Status == StaffSupportStatus.Open)
        {
            Status = StaffSupportStatus.Filled;
        }
    }

    public void Reopen()
    {
        if (Status == StaffSupportStatus.Filled)
        {
            Status = StaffSupportStatus.Open;
        }
    }

    public void Cancel()
    {
        if (Status == StaffSupportStatus.Cancelled)
        {
            throw new BusinessRuleException("support.not_open", "This request is already cancelled.");
        }

        Status = StaffSupportStatus.Cancelled;
    }
}

/// <summary>One employee a manager of another branch put on a support request. Creates the shift at the requesting branch.</summary>
public sealed class StaffSupportAssignment : AuditableEntity<Guid>
{
    private StaffSupportAssignment()
    {
    }

    public StaffSupportAssignment(Guid requestId, Guid offeringBranchId, Guid employeeId, Guid shiftAssignmentId, Guid? assignedBy)
    {
        Id = Guid.NewGuid();
        RequestId = requestId;
        OfferingBranchId = offeringBranchId;
        EmployeeId = employeeId;
        ShiftAssignmentId = shiftAssignmentId;
        AssignedBy = assignedBy;
        Status = StaffSupportAssignmentStatus.Assigned;
    }

    public Guid RequestId { get; private set; }

    /// <summary>Home branch of the manager who sent the employee.</summary>
    public Guid OfferingBranchId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public Guid? ShiftAssignmentId { get; private set; }

    public Guid? AssignedBy { get; private set; }

    public StaffSupportAssignmentStatus Status { get; private set; }

    public void Withdraw()
    {
        if (Status != StaffSupportAssignmentStatus.Assigned)
        {
            throw new BusinessRuleException("support.assignment_closed", "This assignment can no longer be withdrawn.");
        }

        Status = StaffSupportAssignmentStatus.Withdrawn;
        ShiftAssignmentId = null;
    }
}

/// <summary>
/// How a brand pays its staff (UC-19, FR-17, BR-53). One row per tenant. Full-time staff earn <see cref="FullTimeDayRate"/> per
/// working day, part-time staff <see cref="PartTimeHourRate"/> per hour, and every hour worked in an approved replacement shift
/// earns <see cref="ReplacementHourRate"/>. Hourly pay beyond <see cref="OvertimeAfterHours"/> in one day is multiplied by
/// <see cref="OvertimeMultiplier"/> (the multiplier is an assumption to be checked against current labour regulations).
/// </summary>
public sealed class PayRule : AuditableEntity<Guid>
{
    public const int DefaultStandardWorkingDays = 26;
    public const decimal DefaultSundayOvertimeMultiplier = 2.0m;
    public const decimal DefaultInsuranceRate = 0.105m;

    private PayRule()
    {
    }

    public PayRule(
        Guid tenantId, decimal fullTimeDayRate, decimal partTimeHourRate, decimal replacementHourRate, decimal overtimeAfterHours, decimal overtimeMultiplier,
        int standardWorkingDays = DefaultStandardWorkingDays, decimal sundayOvertimeMultiplier = DefaultSundayOvertimeMultiplier,
        bool insuranceEnabled = true, decimal insuranceRate = DefaultInsuranceRate, decimal fullTimeAllowance = 0, bool allowanceProrated = false)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        Update(
            fullTimeDayRate, partTimeHourRate, replacementHourRate, overtimeAfterHours, overtimeMultiplier,
            standardWorkingDays, sundayOvertimeMultiplier, insuranceEnabled, insuranceRate, fullTimeAllowance, allowanceProrated);
    }

    public Guid TenantId { get; private set; }

    public decimal FullTimeDayRate { get; private set; }

    public decimal PartTimeHourRate { get; private set; }

    public decimal ReplacementHourRate { get; private set; }

    public decimal OvertimeAfterHours { get; private set; }

    public decimal OvertimeMultiplier { get; private set; }

    /// <summary>The working days of a month a full-time base salary is divided by (26 by default).</summary>
    public int StandardWorkingDays { get; private set; } = DefaultStandardWorkingDays;

    /// <summary>Overtime multiplier of a Sunday. Public holidays are not distinguished: the brand has no holiday calendar yet.</summary>
    public decimal SundayOvertimeMultiplier { get; private set; } = DefaultSundayOvertimeMultiplier;

    /// <summary>Whether the employee's insurance share is deducted from a full-time base salary.</summary>
    public bool InsuranceEnabled { get; private set; } = true;

    public decimal InsuranceRate { get; private set; } = DefaultInsuranceRate;

    /// <summary>A fixed monthly allowance of every full-time employee that has a base salary (VND).</summary>
    public decimal FullTimeAllowance { get; private set; }

    /// <summary>False: the allowance is paid in full. True: it is multiplied by paid days / standard working days.</summary>
    public bool AllowanceProrated { get; private set; }

    public void Update(
        decimal fullTimeDayRate, decimal partTimeHourRate, decimal replacementHourRate, decimal overtimeAfterHours, decimal overtimeMultiplier,
        int standardWorkingDays = DefaultStandardWorkingDays, decimal sundayOvertimeMultiplier = DefaultSundayOvertimeMultiplier,
        bool insuranceEnabled = true, decimal insuranceRate = DefaultInsuranceRate, decimal fullTimeAllowance = 0, bool allowanceProrated = false)
    {
        FullTimeDayRate = fullTimeDayRate;
        PartTimeHourRate = partTimeHourRate;
        ReplacementHourRate = replacementHourRate;
        OvertimeAfterHours = overtimeAfterHours;
        OvertimeMultiplier = overtimeMultiplier;
        StandardWorkingDays = standardWorkingDays;
        SundayOvertimeMultiplier = sundayOvertimeMultiplier;
        InsuranceEnabled = insuranceEnabled;
        InsuranceRate = insuranceRate;
        FullTimeAllowance = fullTimeAllowance;
        AllowanceProrated = allowanceProrated;
    }
}

public enum CashClosingStatus
{
    /// <summary>The cashier counted the drawer; the Branch Manager has not confirmed yet.</summary>
    PendingReview,

    /// <summary>The Branch Manager reviewed the difference and closed the shift (BR-55).</summary>
    Confirmed,
}

/// <summary>
/// End-of-shift cash reconciliation of one cashier shift (UC-46, UC-33). The system computes the expected amount from the cash
/// recorded during the shift; the cashier enters what was counted; the Branch Manager reviews any difference and confirms it (BR-55).
/// </summary>
public sealed class CashClosing : AuditableEntity<Guid>, IBranchScoped
{
    private CashClosing()
    {
    }

    public CashClosing(
        Guid tenantId, Guid branchId, Guid assignmentId, Guid employeeId, decimal expectedAmount, decimal countedAmount, string? note, DateTime nowUtc,
        decimal openingAmount = 0, DateTime? sinceUtc = null, Guid? previousClosingId = null)
    {
        OpeningAmount = openingAmount;
        SinceUtc = sinceUtc;
        PreviousClosingId = previousClosingId;
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        AssignmentId = assignmentId;
        EmployeeId = employeeId;
        ExpectedAmount = expectedAmount;
        CountedAmount = countedAmount;
        Difference = countedAmount - expectedAmount;
        CashierNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        SubmittedAtUtc = nowUtc;
        Status = CashClosingStatus.PendingReview;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid AssignmentId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public decimal ExpectedAmount { get; private set; }

    /// <summary>What the previous handover of the branch counted (0 for the first handover of the day): the cash the drawer started from.</summary>
    public decimal OpeningAmount { get; private set; }

    /// <summary>Cash that moved at the branch after this moment (the previous handover, or the start of the shop day) is in the expected amount.</summary>
    public DateTime? SinceUtc { get; private set; }

    public Guid? PreviousClosingId { get; private set; }

    public decimal CountedAmount { get; private set; }

    /// <summary>Counted minus expected: negative when cash is missing, positive when there is more than expected.</summary>
    public decimal Difference { get; private set; }

    public string? CashierNote { get; private set; }

    public DateTime SubmittedAtUtc { get; private set; }

    public CashClosingStatus Status { get; private set; }

    public string? ManagerNote { get; private set; }

    public Guid? ConfirmedBy { get; private set; }

    public DateTime? ConfirmedAtUtc { get; private set; }

    public void Confirm(string? note, Guid? managerId, DateTime nowUtc)
    {
        if (Status == CashClosingStatus.Confirmed)
        {
            throw new BusinessRuleException("cash_closing.already_confirmed", "This cash closing was already confirmed.");
        }

        if (Difference != 0 && string.IsNullOrWhiteSpace(note))
        {
            throw new BusinessRuleException("cash_closing.note_required", "A note is required to confirm a closing with a cash difference (BR-55).");
        }

        Status = CashClosingStatus.Confirmed;
        ManagerNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        ConfirmedBy = managerId;
        ConfirmedAtUtc = nowUtc;
    }
}

/// <summary>
/// Cash taken or paid out by a cashier (a counter sale, a cash refund), recorded by the order and payment flows through
/// <c>CashPaymentRecordedEvent</c>. The expected amount of a cash closing is the sum of the entries of that cashier during the shift.
/// </summary>
public sealed class CashTransaction : Entity<Guid>
{
    private CashTransaction()
    {
    }

    public CashTransaction(Guid sourceEventId, Guid tenantId, Guid branchId, Guid cashierUserId, Guid? orderId, decimal amount, DateTime occurredAtUtc)
    {
        Id = Guid.NewGuid();
        SourceEventId = sourceEventId;
        TenantId = tenantId;
        BranchId = branchId;
        CashierUserId = cashierUserId;
        OrderId = orderId;
        Amount = amount;
        OccurredAtUtc = occurredAtUtc;
    }

    /// <summary>Makes handling a redelivered event idempotent.</summary>
    public Guid SourceEventId { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid CashierUserId { get; private set; }

    public Guid? OrderId { get; private set; }

    /// <summary>Positive for cash received, negative for cash paid back.</summary>
    public decimal Amount { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }
}

/// <summary>
/// A manual correction to someone's pay for a period: a bonus, a deduction, or a fix for a mistake (FR-67, BR-56: payroll adjustments are
/// audited). It is added to the employee's total in the payroll summary of the period its <see cref="WorkDate"/> falls in.
/// </summary>
public sealed class PayrollAdjustment : AuditableEntity<Guid>, IBranchScoped
{
    public const int ReasonMaxLength = 300;

    /// <summary>The sign of an amount that fits a category: Bonus and Allowance add, Penalty and Advance deduct, Other is either.</summary>
    public static bool SignFits(AdjustmentCategory category, decimal amount) => category switch
    {
        AdjustmentCategory.Bonus or AdjustmentCategory.Allowance => amount > 0,
        AdjustmentCategory.Penalty or AdjustmentCategory.Advance => amount < 0,
        _ => amount != 0,
    };

    private PayrollAdjustment()
    {
    }

    public PayrollAdjustment(
        Guid tenantId, Guid branchId, Guid employeeId, DateOnly workDate, decimal amount, string reason, AdjustmentCategory category = AdjustmentCategory.Other)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        EmployeeId = employeeId;
        WorkDate = workDate;
        Amount = amount;
        Reason = reason;
        Category = category;
    }

    public AdjustmentCategory Category { get; private set; } = AdjustmentCategory.Other;

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid EmployeeId { get; private set; }

    /// <summary>The day the adjustment belongs to; it counts in the payroll period that covers this date.</summary>
    public DateOnly WorkDate { get; private set; }

    /// <summary>VND; positive adds to the pay, negative deducts.</summary>
    public decimal Amount { get; private set; }

    public string Reason { get; private set; } = string.Empty;
}

/// <summary>What an adjustment is for. Bonus and Allowance are positive amounts, Penalty and Advance negative; Other keeps either sign.</summary>
public enum AdjustmentCategory
{
    Other,
    Bonus,
    Penalty,
    Advance,
    Allowance,
}

/// <summary>
/// A day of paid leave of a full-time employee: counted as a paid working day in the payroll of the period that covers the date, whether or
/// not there is attendance that day. Locked once the period is finalized, like an adjustment.
/// </summary>
public sealed class PaidLeaveDay : AuditableEntity<Guid>, IBranchScoped
{
    public const int ReasonMaxLength = 300;

    private PaidLeaveDay()
    {
    }

    public PaidLeaveDay(Guid tenantId, Guid branchId, Guid employeeId, DateOnly date, string reason)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        EmployeeId = employeeId;
        Date = date;
        Reason = reason;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public DateOnly Date { get; private set; }

    public string Reason { get; private set; } = string.Empty;
}

/// <summary>Where a full-time employee's day-off request stands.</summary>
public enum LeaveRequestStatus
{
    /// <summary>Waiting for the branch manager.</summary>
    Pending,

    /// <summary>Approved: the day became a paid leave day and the employee's shifts of that day were released.</summary>
    Approved,
    Rejected,

    /// <summary>The employee took the request back while it was waiting.</summary>
    Withdrawn,
}

/// <summary>
/// A full-time employee asking the branch manager for a whole day off. Approving it makes the day a <see cref="PaidLeaveDay"/>
/// (a paid working day in the payroll) and releases the shifts the manager had given the employee that day.
/// </summary>
public sealed class LeaveRequest : AuditableEntity<Guid>, IBranchScoped
{
    public const int ReasonMaxLength = 300;

    private LeaveRequest()
    {
    }

    public LeaveRequest(Guid tenantId, Guid branchId, Guid employeeId, DateOnly date, string reason)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        EmployeeId = employeeId;
        Date = date;
        Reason = reason;
        Status = LeaveRequestStatus.Pending;
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid EmployeeId { get; private set; }

    public DateOnly Date { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    public LeaveRequestStatus Status { get; private set; }

    /// <summary>What the manager answered (required when rejecting).</summary>
    public string? ReviewNote { get; private set; }

    public Guid? ReviewedBy { get; private set; }

    public DateTime? ReviewedAtUtc { get; private set; }

    public void Approve(Guid? managerId, string? note, DateTime nowUtc) => Review(LeaveRequestStatus.Approved, managerId, note, nowUtc);

    public void Reject(Guid? managerId, string note, DateTime nowUtc) => Review(LeaveRequestStatus.Rejected, managerId, note, nowUtc);

    public void Withdraw()
    {
        EnsurePending();
        Status = LeaveRequestStatus.Withdrawn;
    }

    private void Review(LeaveRequestStatus next, Guid? managerId, string? note, DateTime nowUtc)
    {
        EnsurePending();
        Status = next;
        ReviewNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        ReviewedBy = managerId;
        ReviewedAtUtc = nowUtc;
    }

    private void EnsurePending()
    {
        if (Status != LeaveRequestStatus.Pending)
        {
            throw new BusinessRuleException("leave.invalid_status", "This leave request has already been answered or withdrawn.");
        }
    }
}
