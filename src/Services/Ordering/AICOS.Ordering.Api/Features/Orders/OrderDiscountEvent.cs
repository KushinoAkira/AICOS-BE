using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AICOS.Ordering.Api.Features.Orders;

/// <summary>Append-only receipt for replacing the manual discount of one takeaway or counter order (the table version is <c>SessionDiscountEvent</c>).</summary>
public sealed class OrderDiscountEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public Guid OrderId { get; set; }
    public Guid ActorId { get; set; }
    public long Revision { get; set; }
    public string RequestHash { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Mode { get; set; } = "";
    public decimal Value { get; set; }
    public decimal BeforeAmount { get; set; }
    public decimal AfterAmount { get; set; }
    public string ResultJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; }
}

internal sealed class OrderDiscountEventMapping : IEntityTypeConfiguration<OrderDiscountEvent>
{
    public void Configure(EntityTypeBuilder<OrderDiscountEvent> b)
    {
        b.ToTable("order_discount_events", t =>
        {
            t.HasCheckConstraint("ck_order_discount_input",
                "mode IN ('AMOUNT','PERCENT') AND value >= 0 AND revision > 0 AND before_amount >= 0 AND after_amount >= 0");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.Reason).HasMaxLength(250).IsRequired();
        b.Property(x => x.Mode).HasMaxLength(10).IsRequired();
        b.Property(x => x.Value).HasPrecision(18, 2);
        b.Property(x => x.BeforeAmount).HasPrecision(18, 2);
        b.Property(x => x.AfterAmount).HasPrecision(18, 2);
        b.Property(x => x.ResultJson).HasColumnType("jsonb");
        b.HasOne<AICOS.Ordering.Api.Domain.Entities.Order>().WithMany()
            .HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.TenantId, x.OrderId, x.Revision }).IsUnique();
    }
}
