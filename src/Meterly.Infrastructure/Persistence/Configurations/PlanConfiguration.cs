using Meterly.Core.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class PlanConfiguration : IEntityTypeConfiguration<Plan>
{
    public void Configure(EntityTypeBuilder<Plan> builder)
    {
        builder.ToTable("Plans");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.RowVersion).IsRowVersion();

        // WHY enums are stored as strings rather than their numeric values: a billing
        // database gets queried directly by support engineers and finance during
        // incidents, and `WHERE Key = 2` requires knowing the enum. It also survives
        // someone reordering the enum members, which with numeric storage silently
        // remaps every historical row to the wrong plan.
        builder.Property(p => p.Key).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(p => p.Interval).HasConversion<string>().HasMaxLength(32).IsRequired();

        builder.Property(p => p.Name).HasMaxLength(100).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(500).IsRequired();
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired().IsFixedLength();

        // Money and the overage rate are integers, never decimal. See Money's remarks.
        builder.Property(p => p.PriceMinor).IsRequired();
        builder.Property(p => p.IncludedCallsPerPeriod).IsRequired();
        builder.Property(p => p.OveragePricePerCallMicros).IsRequired();

        // The catalogue's natural key. Stops a seed script run twice from creating two
        // "Pro monthly" rows that subscriptions then split between.
        builder.HasIndex(p => new { p.Key, p.Interval }).IsUnique();

        // Money is exposed as a computed property; EF would otherwise try to map it.
        builder.Ignore(p => p.Price);
    }
}
