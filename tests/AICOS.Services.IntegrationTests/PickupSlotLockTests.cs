using AICOS.Ordering.Api.Features.Orders;
using FluentAssertions;

namespace AICOS.Services.IntegrationTests;

/// <summary>
/// The capacity lock of a pickup slot must be the same text in every process: the database hashes it, so all Ordering instances serialise on one lock.
/// Whether two instances really queue on it needs PostgreSQL and is not covered here.
/// </summary>
public sealed class PickupSlotLockTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Branch = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly DateTime Slot = new(2026, 11, 30, 3, 15, 0, DateTimeKind.Utc);

    [Fact]
    public void Name_is_a_fixed_text_for_the_same_slot()
    {
        PickupSlotLock.Name(Tenant, Branch, Slot).Should().Be("aicos:pickup-slot:11111111111141118111111111111111:22222222222242228222222222222222:20261130T031500Z");
    }

    [Fact]
    public void Name_does_not_depend_on_the_kind_of_the_date()
    {
        var unspecified = new DateTime(Slot.Ticks, DateTimeKind.Unspecified);
        PickupSlotLock.Name(Tenant, Branch, unspecified).Should().Be(PickupSlotLock.Name(Tenant, Branch, Slot));
    }

    [Fact]
    public void Name_differs_by_brand_branch_and_slot()
    {
        var baseName = PickupSlotLock.Name(Tenant, Branch, Slot);
        PickupSlotLock.Name(Guid.NewGuid(), Branch, Slot).Should().NotBe(baseName);
        PickupSlotLock.Name(Tenant, Guid.NewGuid(), Slot).Should().NotBe(baseName);
        PickupSlotLock.Name(Tenant, Branch, Slot.AddMinutes(15)).Should().NotBe(baseName);
    }
}
