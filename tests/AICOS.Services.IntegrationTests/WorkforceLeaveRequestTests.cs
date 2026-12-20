using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Security;

namespace AICOS.Services.IntegrationTests;

/// <summary>A full-time employee asks the branch manager for a whole day off; approving makes it a paid leave day and releases the shifts of that day.</summary>
public sealed class WorkforceLeaveRequestTests : WorkforceTestBase
{
    private const string Leave = $"{Api}/leave-requests";
    private const string PaidLeave = $"{Api}/payroll/paid-leave";

    private Task<HttpResponseMessage> Ask(HttpClient staff, DateOnly date, string reason = "Việc gia đình") =>
        staff.Post(Leave, new { date = D(date), reason });

    [Fact]
    public async Task Approving_a_request_makes_a_paid_leave_day_and_releases_the_shifts_of_that_day()
    {
        var shift = await NewShiftAsync("Sáng", "07:00", "12:00");
        var (user, employee) = await NewEmployeeAsync("Bình", contract: "FullTime");
        var staff = Staff(user);
        var day = Monday.AddDays(2);
        var assigned = await Manager.PostOk($"{Api}/shift-assignments", new { employeeId = employee, workShiftId = shift, workDate = D(day) });

        var created = await staff.PostOk(Leave, new { date = D(day), reason = "Việc gia đình" });
        created.GetProperty("status").GetString().Should().Be("Pending");
        (await staff.GetFromJsonAsync<JsonElement>($"{Leave}/mine")).GetArrayLength().Should().Be(1);
        (await Manager.GetFromJsonAsync<JsonElement>($"{Leave}?status=Pending")).GetArrayLength().Should().Be(1);

        var approved = await Manager.PostOk($"{Leave}/{created.Id()}/approve", new { });
        approved.GetProperty("status").GetString().Should().Be("Approved");

        var paid = await Manager.GetFromJsonAsync<JsonElement>($"{PaidLeave}?from={D(Monday)}&to={D(Monday.AddDays(6))}");
        paid.GetArrayLength().Should().Be(1);
        paid[0].GetProperty("date").GetString().Should().Be(D(day));

        var mine = await staff.GetFromJsonAsync<JsonElement>($"{Api}/shift-assignments/mine?from={D(day)}&to={D(day)}");
        mine.EnumerateArray().Single(a => a.Id() == assigned.Id()).GetProperty("status").GetString().Should().Be("Declined");
        await Manager.Post($"{Leave}/{created.Id()}/approve", new { }).ShouldBe(422, "leave.invalid_status");
    }

    [Fact]
    public async Task Only_full_time_staff_ask_for_a_day_off_and_only_for_a_day_that_is_not_over()
    {
        var (partUser, _) = await NewEmployeeAsync("An", contract: "PartTime");
        await Ask(Staff(partUser), Monday.AddDays(1)).ShouldBe(422, "leave.full_time_only");

        var (user, _) = await NewEmployeeAsync("Bình", contract: "FullTime");
        var staff = Staff(user);
        await Ask(staff, Monday.AddDays(-1)).ShouldBe(400);
        await staff.Post(Leave, new { date = D(Monday.AddDays(1)) }).ShouldBe(400);
        await Ask(staff, Monday.AddDays(1)).ShouldBe(201);
        await Ask(staff, Monday.AddDays(1)).ShouldBe(409, "leave.duplicate");
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_and_the_employee_can_withdraw_a_waiting_request()
    {
        var (user, _) = await NewEmployeeAsync("Bình", contract: "FullTime");
        var staff = Staff(user);
        var first = await staff.PostOk(Leave, new { date = D(Monday.AddDays(1)), reason = "Khám bệnh" });

        await Manager.Post($"{Leave}/{first.Id()}/reject", new { }).ShouldBe(400);
        var rejected = await Manager.PostOk($"{Leave}/{first.Id()}/reject", new { note = "Cuối tuần thiếu người" });
        rejected.GetProperty("status").GetString().Should().Be("Rejected");
        rejected.GetProperty("reviewNote").GetString().Should().Be("Cuối tuần thiếu người");
        await staff.DeleteAsync($"{Leave}/{first.Id()}").ShouldBe(422, "leave.invalid_status");

        var second = await staff.PostOk(Leave, new { date = D(Monday.AddDays(1)), reason = "Khám bệnh lại" });
        await staff.DeleteAsync($"{Leave}/{second.Id()}").ShouldBe(204);
        (await Manager.GetFromJsonAsync<JsonElement>($"{PaidLeave}?from={D(Monday)}&to={D(Monday.AddDays(6))}")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_manager_of_another_branch_cannot_answer_the_request()
    {
        var (user, _) = await NewEmployeeAsync("Bình", contract: "FullTime");
        var created = await Staff(user).PostOk(Leave, new { date = D(Monday.AddDays(1)), reason = "Việc nhà" });

        await Manager2.Post($"{Leave}/{created.Id()}/approve", new { }).ShouldBe(403);
        await Manager2.Post($"{Leave}/{created.Id()}/reject", new { note = "x" }).ShouldBe(403);
        (await Manager2.GetFromJsonAsync<JsonElement>($"{Leave}")).GetArrayLength().Should().Be(0);
    }
}
