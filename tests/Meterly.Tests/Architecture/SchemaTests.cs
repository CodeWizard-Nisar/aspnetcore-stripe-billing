using Meterly.Core.Integration;
using Meterly.Core.Usage;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Tests.Architecture;

/// <summary>
/// Asserts the constraints the correctness of the whole system rests on, by inspecting
/// the EF Core model rather than a live database.
/// </summary>
/// <remarks>
/// WHY these are worth testing: the unique index on StripeEventId is not a performance
/// detail, it IS the exactly-once guarantee. Someone removing it to "fix" a duplicate-key
/// exception in a log would silently re-enable double-processing of every billing event.
/// A test that names the constraint and says why makes that a conversation rather than a
/// commit.
///
/// No database is needed: the model is built from the configurations at design time, so
/// this runs in CI with nothing installed.
/// </remarks>
public class SchemaTests
{
    private static MeterlyDbContext BuildContext()
    {
        var options = new DbContextOptionsBuilder<MeterlyDbContext>()
            .UseSqlServer("Server=unused;Database=unused;Trusted_Connection=True;")
            .Options;

        return new MeterlyDbContext(options);
    }

    [Fact]
    public void Webhook_event_id_is_unique()
    {
        using var db = BuildContext();

        var entity = db.Model.FindEntityType(typeof(WebhookEvent))!;

        var hasUniqueIndex = entity.GetIndexes().Any(i =>
            i.IsUnique
            && i.Properties.Count == 1
            && i.Properties[0].Name == nameof(WebhookEvent.StripeEventId));

        Assert.True(
            hasUniqueIndex,
            "The unique index on WebhookEvent.StripeEventId is the exactly-once mechanism " +
            "for webhook delivery. Without it, a retried delivery is applied twice.");
    }

    [Fact]
    public void Usage_is_deduplicated_per_customer()
    {
        using var db = BuildContext();

        var entity = db.Model.FindEntityType(typeof(UsageRecord))!;

        var hasUniqueIndex = entity.GetIndexes().Any(i =>
            i.IsUnique
            && i.Properties.Select(p => p.Name).OrderBy(n => n)
                .SequenceEqual([nameof(UsageRecord.CustomerId), nameof(UsageRecord.DedupeKey)]));

        Assert.True(
            hasUniqueIndex,
            "Without a unique (CustomerId, DedupeKey) index, a retried metering write " +
            "double-counts usage and the customer is billed for calls they never made.");
    }

    [Theory]
    [InlineData(typeof(Meterly.Core.Subscriptions.Subscription), "StripeSubscriptionId")]
    [InlineData(typeof(Meterly.Core.Billing.Invoice), "StripeInvoiceId")]
    [InlineData(typeof(Meterly.Core.Billing.Payment), "StripePaymentIntentId")]
    [InlineData(typeof(Meterly.Core.Customers.Customer), "StripeCustomerId")]
    public void Every_provider_identifier_is_unique(Type entityType, string propertyName)
    {
        // One Stripe object must map to at most one local row. Two rows for one
        // subscription is not a tidiness problem: the two diverge, and which one a query
        // happens to pick decides whether the customer has access.
        using var db = BuildContext();

        var entity = db.Model.FindEntityType(entityType)!;

        var hasUniqueIndex = entity.GetIndexes().Any(i =>
            i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == propertyName);

        Assert.True(hasUniqueIndex, $"{entityType.Name}.{propertyName} must be uniquely indexed.");
    }

    [Fact]
    public void Nothing_cascades_deletes_from_a_customer()
    {
        // Deleting a customer must never silently delete their billing history. The FK
        // should refuse, forcing a deliberate decision about financial records — which is
        // also what retention obligations require.
        using var db = BuildContext();

        var cascading = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetForeignKeys())
            .Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade)
            .Select(fk => $"{fk.DeclaringEntityType.ClrType.Name} -> {fk.PrincipalEntityType.ClrType.Name}")
            .ToList();

        Assert.Empty(cascading);
    }

    [Fact]
    public void Enums_are_stored_as_strings()
    {
        // So that `WHERE Status = 'PastDue'` works for a support engineer at 2am, and so
        // that reordering an enum member does not silently remap historical rows.
        using var db = BuildContext();

        var numericEnums = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties())
            .Where(p => (Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType).IsEnum)
            .Where(p => p.GetProviderClrType() != typeof(string))
            .Select(p => $"{p.DeclaringType.ClrType.Name}.{p.Name}")
            .ToList();

        Assert.Empty(numericEnums);
    }
}
