using Meterly.Core.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
{
    public void Configure(EntityTypeBuilder<Customer> builder)
    {
        builder.ToTable("Customers");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.RowVersion).IsRowVersion();

        builder.Property(c => c.Email).HasMaxLength(320).IsRequired();
        builder.Property(c => c.DisplayName).HasMaxLength(200).IsRequired();

        // Stripe ids are documented as opaque and length is not guaranteed, but 255 is
        // comfortably above anything they issue. WHY bound it at all rather than
        // nvarchar(max): an unbounded column cannot be indexed, and this one must be.
        builder.Property(c => c.StripeCustomerId).HasMaxLength(255);

        builder.HasIndex(c => c.Email).IsUnique();

        // A FILTERED unique index, which is the interesting part.
        //
        // StripeCustomerId is null for every Free-tier customer, and SQL Server treats
        // NULLs as equal for uniqueness purposes — so a plain unique index would allow
        // exactly ONE customer without a Stripe id and reject the rest. The filter
        // excludes nulls from the constraint, giving "unique among those that have one",
        // which is what we actually mean. Getting this wrong is a classic: everything
        // works until the second free signup.
        builder
            .HasIndex(c => c.StripeCustomerId)
            .IsUnique()
            .HasFilter("[StripeCustomerId] IS NOT NULL");

        builder.Navigation(c => c.Subscriptions).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(c => c.CreditPacks).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(c => c.Invoices).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}
