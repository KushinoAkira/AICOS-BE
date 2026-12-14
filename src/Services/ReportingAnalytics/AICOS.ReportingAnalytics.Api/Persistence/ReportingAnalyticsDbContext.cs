using AICOS.ReportingAnalytics.Api.Features.Reports;
using AICOS.BuildingBlocks.Persistence;
using AICOS.ReportingAnalytics.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AICOS.ReportingAnalytics.Api.Persistence;

public sealed class ReportingAnalyticsDbContext(DbContextOptions<ReportingAnalyticsDbContext> options) : AicosDbContext(options)
{
    protected override string Schema => ReportingAnalyticsService.Info.Schema;

    public DbSet<CollectionFact> CollectionFacts => Set<CollectionFact>();
    public DbSet<OrderFact> OrderFacts => Set<OrderFact>();
}

internal sealed class OrderFactConfiguration : IEntityTypeConfiguration<OrderFact>
{
    public void Configure(EntityTypeBuilder<OrderFact> builder)
    {
        builder.ToTable("order_facts", t =>
        {
            t.HasCheckConstraint("ck_order_facts_amounts", "total_amount >= 0 AND paid_amount >= 0 AND refunded_amount >= 0 AND discount_amount >= 0 AND cancelled_amount >= 0");
        });
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).ValueGeneratedNever();
        builder.Property(f => f.OrderType).HasMaxLength(20).IsRequired();
        builder.Property(f => f.PaymentMethod).HasMaxLength(20);
        builder.Property(f => f.TotalAmount).HasPrecision(18, 0);
        builder.Property(f => f.PaidAmount).HasPrecision(18, 0);
        builder.Property(f => f.RefundedAmount).HasPrecision(18, 0);
        builder.Property(f => f.DiscountAmount).HasPrecision(18, 0);
        builder.Property(f => f.CancelledAmount).HasPrecision(18, 0);
        builder.Property(f => f.PromotionCode).HasMaxLength(50);
        builder.Property(f => f.CancelReason).HasMaxLength(500);
        builder.OwnsMany(f => f.Items, items => items.ToJson("items"));
        builder.Ignore(f => f.IsPaid);
        builder.Ignore(f => f.Counts);

        builder.HasIndex(f => new { f.TenantId, f.BranchId, f.PlacedAtUtc });
        builder.HasIndex(f => new { f.TenantId, f.BranchId, f.PaidAtUtc });
    }
}
