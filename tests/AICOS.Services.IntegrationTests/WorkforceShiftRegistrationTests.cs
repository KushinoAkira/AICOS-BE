using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;

namespace AICOS.Services.IntegrationTests;

/// <summary>Employees register for shifts themselves and the Branch Manager approves, rejects or edits them; a shift is only swapped between the same role.</summary>
public sealed class WorkforceShiftRegistrationTests : WorkforceTestBase
{
    private const string Assignments = $"{Api}/shift-assignments";

    private async Task<JsonElement> RegisterAsync(HttpClient staff, Guid shift, DateOnly date) =>
        await staff.PostOk($"{Assignments}/register", new { workShiftId = shift, workDate = D(date) });

    [Fact]
    public async Task A_registration_waits_for_the_manager_and_only_counts_once_approved()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var (user, _) = await NewEmployeeAsync("An");
        var staff = Staff(user);

        var registration = await RegisterAsync(staff, shift, Monday.AddDays(1));
        registration.GetProperty("status").GetString().Should().Be("Requested");

        // A pending registration cannot be used for attendance.
        SetLocal(Monday.AddDays(1), 7, 0);
        await staff.Post($"{Api}/attendance/check-in", new { assignmentId = registration.Id() }).ShouldBe(422);

        var approved = await Manager.PostOk($"{Assignments}/{registration.Id()}/approve", new { });
        approved.GetProperty("status").GetString().Should().Be("Confirmed");
        await Manager.Post($"{Assignments}/{registration.Id()}/approve", new { }).ShouldBe(422, "shift.invalid_status");
    }

    [Fact]
    public async Task A_full_time_employee_does_not_register_the_manager_schedules_them_and_they_confirm()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var (user, employee) = await NewEmployeeAsync("Bình Toàn Thời Gian", contract: "FullTime");
        var staff = Staff(user);

        await staff.Post($"{Assignments}/register", new { workShiftId = shift, workDate = D(Monday.AddDays(1)) })
            .ShouldBe(422, "shift.fulltime_scheduled_by_manager");

        // The schedule the manager makes for them is theirs to confirm.
        var assigned = await Manager.PostOk(Assignments, new { employeeId = employee, workShiftId = shift, workDate = D(Monday.AddDays(1)) });
        var confirmed = await staff.PostOk($"{Assignments}/{assigned.Id()}/confirm", new { });
        confirmed.GetProperty("status").GetString().Should().Be("Confirmed");
    }

    [Fact]
    public async Task Registering_is_limited_to_the_own_branch_overlaps_and_the_past()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var overlapping = await NewShiftAsync("Trưa", "11:00", "15:00");
        var otherBranchShift = await NewShiftAsync("Sáng B2", "07:00", "12:00", B2);
        var (user, _) = await NewEmployeeAsync("An");
        var staff = Staff(user);

        await RegisterAsync(staff, shift, Monday.AddDays(1));
        await staff.Post($"{Assignments}/register", new { workShiftId = shift, workDate = D(Monday.AddDays(1)) }).ShouldBe(409, "shift.overlap");
        await staff.Post($"{Assignments}/register", new { workShiftId = overlapping, workDate = D(Monday.AddDays(1)) }).ShouldBe(409, "shift.overlap");
        await staff.Post($"{Assignments}/register", new { workShiftId = otherBranchShift, workDate = D(Monday.AddDays(2)) }).ShouldBe(404);
        await staff.Post($"{Assignments}/register", new { workDate = D(Monday.AddDays(2)) }).ShouldBe(400);
        await staff.Post($"{Assignments}/register", new { workShiftId = shift, workDate = D(Monday.AddDays(-30)) }).ShouldBe(400);
    }

    [Fact]
    public async Task The_manager_can_reject_and_the_employee_can_withdraw_a_pending_registration()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var (user, _) = await NewEmployeeAsync("An");
        var staff = Staff(user);

        var first = await RegisterAsync(staff, shift, Monday.AddDays(1));
        var rejected = await Manager.PostOk($"{Assignments}/{first.Id()}/reject", new { reason = "Đủ người" });
        rejected.GetProperty("status").GetString().Should().Be("Rejected");
        rejected.GetProperty("declineReason").GetString().Should().Be("Đủ người");

        var second = await RegisterAsync(staff, shift, Monday.AddDays(2));
        await staff.DeleteAsync($"{Assignments}/{second.Id()}/registration").ShouldBe(204);

        var third = await RegisterAsync(staff, shift, Monday.AddDays(3));
        await Manager.PostOk($"{Assignments}/{third.Id()}/approve", new { });
        await staff.DeleteAsync($"{Assignments}/{third.Id()}/registration").ShouldBe(422, "shift.invalid_status");
    }

    [Fact]
    public async Task The_manager_can_move_a_registration_to_another_shift_or_date()
    {
        var morning = await NewShiftAsync("Sáng", "07:00", "12:00");
        var evening = await NewShiftAsync("Tối", "17:00", "22:00");
        var (user, _) = await NewEmployeeAsync("An");
        var registration = await RegisterAsync(Staff(user), morning, Monday.AddDays(1));

        var edited = await Manager.PutOk($"{Assignments}/{registration.Id()}", new { workShiftId = evening, workDate = D(Monday.AddDays(2)) });

        edited.GetProperty("workDate").GetString().Should().Be(D(Monday.AddDays(2)));
        edited.GetProperty("startTime").GetString().Should().Be("17:00");
        edited.GetProperty("status").GetString().Should().Be("Requested");
    }

    [Fact]
    public async Task Only_an_employee_with_the_same_role_can_take_over_a_shift()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var (baristaUser, baristaEmployee) = await NewEmployeeAsync("An Pha chế");
        var (otherBaristaUser, otherBaristaEmployee) = await NewEmployeeAsync("Bình Pha chế");
        var (cashierUser, cashierEmployee) = await NewEmployeeAsync("Chi Thu ngân", AicosRoles.Cashier);
        var assignment = await AssignAsync(baristaEmployee, shift, Monday.AddDays(1));
        var replacement = await Staff(baristaUser).PostOk($"{Api}/replacement-shifts", new { assignmentId = assignment, reason = "Bận" });

        // The cashier cannot register for it and cannot be put on it by the manager.
        await Staff(cashierUser, AicosRoles.Cashier).Post($"{Api}/replacement-shifts/{replacement.Id()}/register", new { note = "" }).ShouldBe(422, "replacement.role_mismatch");
        await Manager.Post($"{Api}/replacement-shifts/{replacement.Id()}/approve", new { employeeId = cashierEmployee }).ShouldBe(422, "replacement.role_mismatch");

        // A colleague with the same role can.
        await Staff(otherBaristaUser).PostOk($"{Api}/replacement-shifts/{replacement.Id()}/register", new { note = "" });
        var filled = await Manager.PostOk($"{Api}/replacement-shifts/{replacement.Id()}/approve", new { employeeId = otherBaristaEmployee });
        filled.GetProperty("status").GetString().Should().Be("Filled");
    }
}
