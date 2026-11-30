namespace AICOS.Ordering.Api.Features.Orders;

/// <summary>
/// The PostgreSQL advisory-lock name that serialises the capacity check of one pickup slot. It is a plain string (hashed by the database), so every Ordering
/// instance computes the same lock for the same brand, branch and slot; a per-process hash would let two instances each see a free place and overbook it.
/// </summary>
public static class PickupSlotLock
{
    public static string Name(Guid tenantId, Guid branchId, DateTime slotStartUtc) =>
        $"aicos:pickup-slot:{tenantId:N}:{branchId:N}:{DateTime.SpecifyKind(slotStartUtc, DateTimeKind.Utc):yyyyMMddTHHmmssZ}";
}
