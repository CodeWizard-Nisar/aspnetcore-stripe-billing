using Meterly.Core.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("Payments");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.RowVersion).IsRowVersion();

        builder.Property(p => p.StripePaymentIntentId).HasMaxLength(255).IsRequired();
        builder.Property(p => p.StripeChargeId).HasMaxLength(255);
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(p => p.Currency).HasMaxLength(3).IsRequired().IsFixedLength();
        builder.Property(p => p.FailureCode).HasMaxLength(100);
        builder.Property(p => p.DeclineCode).HasMaxLength(100);
        builder.Property(p => p.FailureMessage).HasMaxLength(1000);
        builder.Property(p => p.CardBrand).HasMaxLength(50);
        builder.Property(p => p.CardLast4).HasMaxLength(4).IsFixedLength();
        builder.Property(p => p.LastSyncedEventId).HasMaxLength(255);

        builder.HasIndex(p => p.StripePaymentIntentId).IsUnique();

        // Refunds arrive as `charge.refunded`, which identifies the charge, not the
        // intent — so the handler must be able to find the payment by charge id. Filtered
        // because the column is null for intents that never produced a charge.
        builder
            .HasIndex(p => p.StripeChargeId)
            .HasFilter("[StripeChargeId] IS NOT NULL");

        builder.HasIndex(p => p.InvoiceId);
        builder.HasIndex(p => new { p.CustomerId, p.Status });

        builder
            .HasOne(p => p.Customer)
            .WithMany()
            .HasForeignKey(p => p.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .HasOne(p => p.Invoice)
            .WithMany(i => i.Payments)
            .HasForeignKey(p => p.InvoiceId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Ignore(p => p.Amount);
        builder.Ignore(p => p.AmountRefunded);
        builder.Ignore(p => p.NetAmount);
    }
}
