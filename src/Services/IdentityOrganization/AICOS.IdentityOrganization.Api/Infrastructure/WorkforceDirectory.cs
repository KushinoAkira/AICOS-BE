using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Http;

namespace AICOS.IdentityOrganization.Api.Infrastructure;

/// <summary>A branch the signed-in staff member may work at, as the schedule of Workforce sees it.</summary>
public sealed record StaffBranchInfo(
    Guid BranchId,
    bool IsHomeBranch,
    DateOnly? NextWorkDate,
    string? NextShiftName,
    TimeOnly? NextStartTime,
    TimeOnly? NextEndTime,
    int UpcomingShifts);

/// <summary>
/// Asks the Workforce service which branches the caller may work at (BR-05 / BR-12).
/// The shift plan is the only truth: a branch is allowed while the person has a shift scheduled there.
/// </summary>
public interface IWorkforceDirectory
{
    Task<List<StaffBranchInfo>> MyBranchesAsync(CancellationToken cancellationToken = default);
}

internal sealed class HttpWorkforceDirectory(HttpClient http) : IWorkforceDirectory
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<StaffBranchInfo>> MyBranchesAsync(CancellationToken cancellationToken = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync("/api/v1/workforce/my-branches", cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new DependencyUnavailableException("workforce");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new DependencyUnavailableException("workforce");
            }

            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
            var rows = body.ValueKind == JsonValueKind.Array ? body.EnumerateArray().ToList() : [];
            var result = new List<StaffBranchInfo>();
            foreach (var row in rows)
            {
                if (!row.TryGetProperty("branchId", out var branch) || branch.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(branch.GetString(), out var branchId))
                {
                    continue;
                }

                result.Add(new StaffBranchInfo(
                    branchId,
                    row.TryGetProperty("isHomeBranch", out var home) && home.ValueKind == JsonValueKind.True,
                    row.TryGetProperty("nextWorkDate", out var date) && date.ValueKind == JsonValueKind.String
                        && DateOnly.TryParse(date.GetString(), out var parsed) ? parsed : null,
                    row.TryGetProperty("nextShiftName", out var shiftName) ? shiftName.GetString() : null,
                    row.TryGetProperty("nextStartTime", out var start) && start.ValueKind == JsonValueKind.String
                        && TimeOnly.TryParse(start.GetString(), out var parsedStart) ? parsedStart : null,
                    row.TryGetProperty("nextEndTime", out var end) && end.ValueKind == JsonValueKind.String
                        && TimeOnly.TryParse(end.GetString(), out var parsedEnd) ? parsedEnd : null,
                    row.TryGetProperty("upcomingShifts", out var count) && count.TryGetInt32(out var shifts) ? shifts : 0));
            }

            return result;
        }
    }
}
