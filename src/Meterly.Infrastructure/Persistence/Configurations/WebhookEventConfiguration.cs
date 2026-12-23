using Meterly.Core.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

/// <summary>
/// Mapping for the webhook inbox. The unique index here is the single most important
/// line of schema in the project.
/// </summary>
public class WebhookEventConfiguration : IEntityTypeConfiguration<WebhookEvent>
{
    public void Configure(EntityTypeBuilder<WebhookEvent> builder)
    {
        builder.ToTable("WebhookEvents");
        builder.HasKey(w => w.Id);
        builder.Property(w => w.RowVersion).IsRowVersion();

        builder.Property(w => w.StripeEventId).HasMaxLength(255).IsRequired();
        builder.Property(w => w.EventType).HasMaxLength(255).IsRequired();
        builder.Property(w => w.ApiVersion).HasMaxLength(64);
        builder.Property(w => w.RelatedObjectId).HasMaxLength(255);
        builder.Property(w => w.LastError).HasMaxLength(2000);

        builder.Property(w => w.Status).HasConversion<string>().HasMaxLength(32).IsRequired();

        // The raw body, unbounded. Stripe event payloads with expanded objects can exceed
        // 8KB, and truncating one destroys the ability to replay it — which is the whole
        // reason the payload is stored.
        //
        // NO HasColumnType, deliberately. A required string with no maximum length already
        // resolves to nvarchar(max) on SQL Server, so naming the type added nothing and cost
        // portability: "max" is SQL Server's spelling and every other provider rejects it,
        // which made the model impossible to create on anything else. That mattered the
        // moment step 2 needed a test against an engine that actually enforces unique
        // indexes, since the EF in-memory provider enforces nothing. The generated SQL Server
        // column is byte-for-byte what it was.
        builder.Property(w => w.Payload).IsRequired();

        // ===== EXACTLY-ONCE DELIVERY, IN ONE LINE =====
        //
        // Not a distributed lock. Not a Redis SETNX. Not "SELECT then INSERT", which
        // races: two concurrent deliveries of the same event both see no row, both
        // insert, and you have applied the event twice.
        //
        // A unique index pushes the decision into the one component that can arbitrate it
        // atomically — the database. The second INSERT fails with error 2601/2627, the
        // endpoint catches that specific number, and returns 200 because a duplicate
        // delivery is a success from Stripe's point of view: we already have it.
        builder.HasIndex(w => w.StripeEventId).IsUnique();

        // The queue query: "give me the next events to process". Filtered to rows that
        // are not finished, because Processed rows accumulate forever (they are the audit
        // trail) and the worker must never scan them.
        builder
            .HasIndex(w => new { w.Status, w.NextAttemptAt })
            .HasFilter("[Status] IN ('Pending', 'Processing')");

        // Serves the admin webhook log, newest first, and the per-subscription timeline.
        builder.HasIndex(w => w.ReceivedAt).IsDescending();
        builder.HasIndex(w => new { w.RelatedObjectId, w.EventCreatedAt });

        // Serves the dead-letter view in admin. A dead letter nobody looks at is a
        // deleted message with extra steps, so this index exists to make the screen that
        // shows them cheap enough that it can sit on a dashboard.
        builder
            .HasIndex(w => w.ProcessedAt)
            .HasFilter("[Status] = 'DeadLettered'");

        builder.Ignore(w => w.IsTerminal);
    }
}
