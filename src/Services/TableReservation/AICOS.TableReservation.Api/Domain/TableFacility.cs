using AICOS.BuildingBlocks.Domain;

namespace AICOS.TableReservation.Api.Domain;

/// <summary>What a place on the map of a branch is (the guest app draws and names it).</summary>
public enum FacilityKind
{
    Wc,
    Bar,
    Cashier,
    Stairs,
    Entrance,
    AirConditioned,
    Outdoor,
    Balcony,
}

/// <summary>
/// A place on the floor plan that is not a table: a toilet, the bar, the cashier, the stairs, the entrance, or a zone (air-conditioned, outdoor,
/// balcony). It stands on the same grid as the tables: <see cref="PositionX"/>/<see cref="PositionY"/> is its first cell, and it covers
/// <see cref="Width"/> columns and <see cref="Height"/> rows. A zone may cover tables, so cells are not exclusive.
/// </summary>
public sealed class TableFacility : AuditableEntity<Guid>, IBranchScoped
{
    public const int NoteMaxLength = 100;

    private TableFacility()
    {
    }

    public TableFacility(Guid tenantId, Guid branchId, Guid areaId, FacilityKind kind, int positionX, int positionY, int width, int height, string? note)
    {
        Id = Guid.NewGuid();
        TenantId = tenantId;
        BranchId = branchId;
        Update(areaId, kind, positionX, positionY, width, height, note);
    }

    public Guid TenantId { get; private set; }

    public Guid BranchId { get; private set; }

    public Guid AreaId { get; private set; }

    public FacilityKind Kind { get; private set; }

    public int PositionX { get; private set; }

    public int PositionY { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public string? Note { get; private set; }

    public void Update(Guid areaId, FacilityKind kind, int positionX, int positionY, int width, int height, string? note)
    {
        AreaId = areaId;
        Kind = kind;
        PositionX = positionX;
        PositionY = positionY;
        Width = width;
        Height = height;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }
}
