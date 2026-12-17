using Meterly.Core.Checkout;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class CheckoutAttemptConfiguration : IEntityTypeConfiguration<CheckoutAttempt>
{
    public void Configure(EntityTypeBuilder<CheckoutAttempt> builder)
    {
        builder.ToTable("CheckoutAttempts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.RowVersion).IsRowVersion();

        builder.Property(a => a.PlanKey).HasMaxLength(64).IsRequired();
        builder.Property(a => a.StripePriceId).HasMaxLength(255).IsRequired();
        builder.Property(a => a.StripeCheckoutSessionId).HasMaxLength(255);

        // Bounded, and the domain truncates to match. See CheckoutAttempt.Fail.
        builder.Property(a => a.FailureReason).HasMaxLength(500);

        // Stored as text, like every other enum in this schema. WHY: a billing database
        // gets read by people during incidents, often through whatever query tool is to
        // hand, and `Status = 4` requires them to find the C# enum to interpret a refund
        // decision. Four bytes per row is not the constraint here.
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(32).IsRequired();

        // Unique, because one attempt has at most one Checkout Session. Filtered because
        // the column is null for every Pending row, and SQL Server treats NULLs as EQUAL
        // for uniqueness purposes — without the filter the second Pending row in the table
        // violates the index.
        builder
            .HasIndex(a => a.StripeCheckoutSessionId)
            .IsUnique()
            .HasFilter("[StripeCheckoutSessionId] IS NOT NULL");

        // Serves the admin timeline: this customer's attempts, newest first.
        builder.HasIndex(a => new { a.CustomerId, a.CreatedAt });

        // Serves the reconciliation sweep in Phase 5: "find attempts that never finished".
        // Filtered to the two non-terminal states, because the overwhelming majority of
        // rows are Completed and the job never wants to see them. A filtered index here is
        // the difference between a scan of every purchase ever made and a seek of the few
        // that are still open.
        builder
            .HasIndex(a => a.Status)
            .HasFilter("[Status] IN ('Pending', 'SessionCreated')");

        // WithMany() with NO inverse navigation on Customer, deliberately.
        //
        // WHY, when Customer does expose Subscriptions, CreditPacks and Invoices: those
        // are bounded sets that someone might reasonably want loaded with the customer.
        // Checkout attempts are an append-only log that grows every time anyone clicks a
        // buy button, failures included. Exposing customer.CheckoutAttempts invites
        // somebody to enumerate it — and the day a customer has ten thousand attempts, the
        // page that innocently touches that property pulls all of them into memory. Omit
        // the navigation and the only way to read attempts is a deliberate, filtered query
        // against the DbSet. The schema is identical; what differs is which mistakes the
        // API makes possible.
        builder
            .HasOne(a => a.Customer)
            .WithMany()
            .HasForeignKey(a => a.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Ignore(a => a.IdempotencyKey);
        builder.Ignore(a => a.IsTerminal);
    }
}
