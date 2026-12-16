using Meterly.Core.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class CreditPackConfiguration : IEntityTypeConfiguration<CreditPack>
{
    public void Configure(EntityTypeBuilder<CreditPack> builder)
    {
        builder.ToTable("CreditPacks");
        builder.HasKey(cp => cp.Id);
        builder.Property(cp => cp.RowVersion).IsRowVersion();

        builder.Property(cp => cp.Currency).HasMaxLength(3).IsRequired().IsFixedLength();

        // Serves the quota check: "which packs can this customer spend from, oldest
        // expiry first?". Filtered to packs with balance left, because depleted packs are
        // kept forever as purchase history and would otherwise dominate the index.
        builder
            .HasIndex(cp => new { cp.CustomerId, cp.ExpiresAt })
            .HasFilter("[CallsRemaining] > 0");

        builder.HasIndex(cp => cp.PaymentId);

        builder
            .HasOne(cp => cp.Customer)
            .WithMany(c => c.CreditPacks)
            .HasForeignKey(cp => cp.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Ignore(cp => cp.PricePaid);
    }
}
