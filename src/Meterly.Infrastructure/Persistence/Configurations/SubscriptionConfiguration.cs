using Meterly.Core.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class SubscriptionConfiguration : IEntityTypeConfiguration<Subscription>
{
    public void Configure(EntityTypeBuilder<Subscription> builder)
    {
        builder.ToTable("Subscriptions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.RowVersion).IsRowVersion();

        builder.Property(s => s.StripeSubscriptionId).HasMaxLength(255).IsRequired();
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(s => s.LastSyncedEventId).HasMaxLength(255);

        // THE idempotency guarantee for subscriptions. A `checkout.session.completed`
        // delivered twice must not create two subscription rows for one Stripe
        // subscription, and this constraint makes that structurally impossible rather
        // than dependent on a handler remembering to check first (which races anyway).
        builder.HasIndex(s => s.StripeSubscriptionId).IsUnique();

        // Serves "what is this customer's live subscription?", run on every page load.
        builder.HasIndex(s => new { s.CustomerId, s.Status });

        // Serves the Worker's dunning sweep and the trial-ending reminder: find
        // subscriptions whose period or trial boundary is near. Filtered so it stays
        // small — terminal subscriptions are the bulk of the table over time and the
        // Worker never looks at them.
        builder
            .HasIndex(s => s.CurrentPeriodEnd)
            .HasFilter("[Status] IN ('Trialing', 'Active', 'PastDue')");

        builder
            .HasOne(s => s.Customer)
            .WithMany(c => c.Subscriptions)
            .HasForeignKey(s => s.CustomerId)
            // WHY Restrict and not Cascade: deleting a customer must not silently delete
            // their billing history. If something tries, the FK should refuse and force a
            // deliberate decision about the financial records — which is also what data
            // retention obligations require. Cascade delete on billing tables is how
            // "GDPR erasure" turns into "we cannot file our accounts".
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .HasOne(s => s.Plan)
            .WithMany()
            .HasForeignKey(s => s.PlanId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Ignore(s => s.CurrentBillingPeriod);
        builder.Ignore(s => s.GrantsProductAccess);
    }
}
