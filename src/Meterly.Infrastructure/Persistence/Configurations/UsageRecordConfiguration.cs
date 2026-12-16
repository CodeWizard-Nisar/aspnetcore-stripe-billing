using Meterly.Core.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class UsageRecordConfiguration : IEntityTypeConfiguration<UsageRecord>
{
    public void Configure(EntityTypeBuilder<UsageRecord> builder)
    {
        builder.ToTable("UsageRecords");
        builder.HasKey(u => u.Id);

        // NOTE: no RowVersion on this table, unlike every other one.
        //
        // WHY: usage rows are append-only. Nothing updates a UsageRecord except
        // MarkReported, and that is driven by a single-threaded job selecting unreported
        // rows. A concurrency token costs 8 bytes a row plus a check on every write, and
        // this is by far the highest-volume table in the schema — it will hold millions of
        // rows where the others hold thousands. Paying for a guarantee you do not need, on
        // the one table where the cost actually lands, is the wrong trade.
        //
        // The property exists on Entity, so it has to be explicitly unmapped here. That
        // asymmetry is deliberate and visible rather than hidden behind a second base
        // class — one Ignore with a reason beats an inheritance hierarchy.
        builder.Ignore(u => u.RowVersion);

        builder.Property(u => u.DedupeKey).HasMaxLength(200).IsRequired();
        builder.Property(u => u.Source).HasMaxLength(100).IsRequired();
        builder.Property(u => u.StripeUsageRecordId).HasMaxLength(255);

        // Ingestion idempotency, enforced by the database. A retried metering write hits
        // this and fails, instead of double-counting the customer's usage. Scoped per
        // customer so two customers can legitimately use the same caller-side key.
        builder.HasIndex(u => new { u.CustomerId, u.DedupeKey }).IsUnique();

        // Serves the period-usage sum that every quota check runs.
        builder.HasIndex(u => new { u.CustomerId, u.OccurredAt });

        // Serves Phase 5's "what still needs reporting to Stripe?" sweep. Filtered to
        // unreported rows: once reported, a row is of no further interest to the job, and
        // on a table of millions that filter is the difference between an index seek and
        // a scan.
        builder
            .HasIndex(u => u.OccurredAt)
            .HasFilter("[ReportedAt] IS NULL");

        builder
            .HasOne(u => u.Customer)
            .WithMany()
            .HasForeignKey(u => u.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
