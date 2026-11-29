using AICOS.BuildingBlocks.Exceptions;
using AICOS.BuildingBlocks.Security;
using AICOS.BuildingBlocks.Validation;
using AICOS.TableReservation.Api.Domain;
using AICOS.TableReservation.Api.Features.Areas;
using AICOS.TableReservation.Api.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AICOS.TableReservation.Api.Features.Facilities;

/// <summary>POST/PUT /facilities. <see cref="BranchId"/> is only read for a BrandAdmin on create; a BranchManager works on their own branch.</summary>
public sealed record FacilityRequest(Guid? BranchId, Guid? AreaId, string? Type, int? PositionX, int? PositionY, int? Width, int? Height, string? Note);

public sealed record FacilityResponse(Guid Id, Guid BranchId, Guid AreaId, string Type, int PositionX, int PositionY, int Width, int Height, string? Note)
{
    public static FacilityResponse From(TableFacility f) =>
        new(f.Id, f.BranchId, f.AreaId, f.Kind.ToString(), f.PositionX, f.PositionY, f.Width, f.Height, f.Note);
}

/// <summary>
/// UC-25 Manage Floor Plan - the places that are not tables (toilets, bar, cashier, stairs, entrance, zones). Routes: /api/v1/tables/facilities.
/// Read: staff of the branch. Write: BranchManager of the branch, or the BrandAdmin for any branch of the brand. Guests read them through the
/// public floor plan of the branch.
/// </summary>
public static class FacilityEndpoints
{
    private const int MaxCell = 10000;
    private const int MaxSpan = 50;

    public static void MapFacilityEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/facilities").WithTags("Facilities");

        group.MapGet("/", ListAsync).RequireAuthorization(AicosPolicies.Staff);
        group.MapPost("/", CreateAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(AicosPolicies.Management);
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AicosPolicies.Management);
    }

    private static async Task<List<FacilityResponse>> ListAsync(
        TableReservationDbContext db, ICurrentUser user, IBranchDirectory directory, Guid? branchId, Guid? areaId, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var branch = await Scope.FilterAsync(user, directory, branchId, ct);
        var query = db.TableFacilities.AsNoTracking().Where(f => f.TenantId == tenantId);
        if (branch is not null)
        {
            query = query.Where(f => f.BranchId == branch);
        }

        if (areaId is not null)
        {
            query = query.Where(f => f.AreaId == areaId);
        }

        var rows = await query.OrderBy(f => f.BranchId).ThenBy(f => f.AreaId).ThenBy(f => f.Kind).ThenBy(f => f.PositionY).ThenBy(f => f.PositionX).ToListAsync(ct);
        return rows.Select(FacilityResponse.From).ToList();
    }

    private static async Task<IResult> CreateAsync(
        FacilityRequest r, TableReservationDbContext db, ICurrentUser user, IBranchDirectory directory, CancellationToken ct)
    {
        var (kind, width, height) = Validate(r);
        var tenantId = TenantScope.Require(user);
        var branchId = await BranchScope.ResolveAsync(user, directory, r.BranchId, requireActive: true, ct);
        await EnsureAreaOfBranchAsync(db, tenantId, branchId, r.AreaId!.Value, ct);

        var facility = new TableFacility(tenantId, branchId, r.AreaId!.Value, kind, r.PositionX!.Value, r.PositionY!.Value, width, height, r.Note);
        db.TableFacilities.Add(facility);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/tables/facilities/{facility.Id}", FacilityResponse.From(facility));
    }

    private static async Task<FacilityResponse> UpdateAsync(Guid id, FacilityRequest r, TableReservationDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var (kind, width, height) = Validate(r);
        var facility = await FindAsync(db, user, id, ct);
        await EnsureAreaOfBranchAsync(db, facility.TenantId, facility.BranchId, r.AreaId!.Value, ct);

        facility.Update(r.AreaId!.Value, kind, r.PositionX!.Value, r.PositionY!.Value, width, height, r.Note);
        await db.SaveChangesAsync(ct);
        return FacilityResponse.From(facility);
    }

    private static async Task<IResult> DeleteAsync(Guid id, TableReservationDbContext db, ICurrentUser user, CancellationToken ct)
    {
        var facility = await FindAsync(db, user, id, ct);
        db.TableFacilities.Remove(facility);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static (FacilityKind Kind, int Width, int Height) Validate(FacilityRequest r)
    {
        var errors = new ValidationErrors();
        CommonRules.RequiredId(errors, "AreaId", r.AreaId, "Area");
        var text = r.Type?.Trim();
        FacilityKind kind = default;
        if (string.IsNullOrEmpty(text) || int.TryParse(text, out _) || !Enum.TryParse(text, ignoreCase: true, out kind) || !Enum.IsDefined(kind))
        {
            errors.Add("Type", $"Type must be one of: {string.Join(", ", Enum.GetNames<FacilityKind>())}.");
        }

        if (r.PositionX is null or < 0 or > MaxCell)
        {
            errors.Add("PositionX", $"PositionX is required, between 0 and {MaxCell}.");
        }

        if (r.PositionY is null or < 0 or > MaxCell)
        {
            errors.Add("PositionY", $"PositionY is required, between 0 and {MaxCell}.");
        }

        var width = r.Width ?? 1;
        var height = r.Height ?? 1;
        if (width is < 1 or > MaxSpan)
        {
            errors.Add("Width", $"Width must be between 1 and {MaxSpan} cells.");
        }

        if (height is < 1 or > MaxSpan)
        {
            errors.Add("Height", $"Height must be between 1 and {MaxSpan} cells.");
        }

        if (r.Note is { } note && note.Trim().Length > TableFacility.NoteMaxLength)
        {
            errors.Add("Note", $"Note is at most {TableFacility.NoteMaxLength} characters.");
        }

        errors.ThrowIfAny();
        return (kind, width, height);
    }

    /// <summary>The area must be one of this branch (a facility never stands in an area of another branch or brand).</summary>
    private static async Task EnsureAreaOfBranchAsync(TableReservationDbContext db, Guid tenantId, Guid branchId, Guid areaId, CancellationToken ct)
    {
        if (!await db.TableAreas.AnyAsync(a => a.Id == areaId && a.TenantId == tenantId && a.BranchId == branchId, ct))
        {
            throw new ValidationFailedException("AreaId", "The area does not exist in this branch.");
        }
    }

    private static async Task<TableFacility> FindAsync(TableReservationDbContext db, ICurrentUser user, Guid id, CancellationToken ct)
    {
        var tenantId = TenantScope.Require(user);
        var facility = await db.TableFacilities.FirstOrDefaultAsync(f => f.Id == id && f.TenantId == tenantId, ct) ?? throw new NotFoundException("Facility", id);
        BranchAccess.EnsureCanAccess(user, facility.BranchId);
        return facility;
    }
}
