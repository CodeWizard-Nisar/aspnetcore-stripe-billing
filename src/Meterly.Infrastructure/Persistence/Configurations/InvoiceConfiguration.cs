using Meterly.Core.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
{
    public void Configure(EntityTypeBuilder<Invoice> builder)
    {
        builder.ToTable("Invoices");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.RowVersion).IsRowVersion();

        builder.Property(i => i.StripeInvoiceId).HasMaxLength(255).IsRequired();
        builder.Property(i => i.Number).HasMaxLength(100);
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(i => i.Currency).HasMaxLength(3).IsRequired().IsFixedLength();
        builder.Property(i => i.LastSyncedEventId).HasMaxLength(255);

        // Stripe's hosted URLs are long and signed; 2048 is the practical URL ceiling.
        builder.Property(i => i.HostedInvoiceUrl).HasMaxLength(2048);
        builder.Property(i => i.InvoicePdfUrl).HasMaxLength(2048);

        builder.HasIndex(i => i.StripeInvoiceId).IsUnique();

        // Serves the account page's invoice list, newest first. The descending order is
        // part of the index, not an afterthought — without it SQL Server sorts the whole
        // customer's history on every page load.
        builder.HasIndex(i => new { i.CustomerId, i.CreatedAt })
            .IsDescending(false, true);

        builder.HasIndex(i => i.SubscriptionId);

        builder
            .HasOne(i => i.Customer)
            .WithMany(c => c.Invoices)
            .HasForeignKey(i => i.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Navigation(i => i.Payments).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(i => i.Total);
        builder.Ignore(i => i.AmountPaid);
        builder.Ignore(i => i.AmountRefunded);
        builder.Ignore(i => i.AmountRemaining);
    }
}
