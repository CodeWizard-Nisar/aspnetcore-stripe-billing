using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Usage;

/// <summary>
/// A metered event: the customer consumed <see cref="Quantity"/> API calls at
/// <see cref="OccurredAt"/>.
/// </summary>
/// <remarks>
/// This is the one entity in the model that is NOT a replica. We observed it; nobody can
/// contradict it. That is why it does not implement <see cref="IExternallySynced"/> —
/// there is no provider snapshot to reconcile *into* this row. The flow runs the other
/// way: Phase 5 pushes these to Stripe so it can bill overage.
///
/// Because the flow is outbound, the failure mode is also reversed. A replica's risk is
/// applying a stale update; a usage record's risk is reporting the same consumption to
/// Stripe twice and billing the customer for calls they did not make. Hence
/// <see cref="DedupeKey"/> and <see cref="ReportedAt"/>.
/// </remarks>
public class UsageRecord : Entity
{
    private UsageRecord()
    {
        DedupeKey = string.Empty;
        Source = string.Empty;
    }

    public UsageRecord(
        Customer customer,
        long quantity,
        DateTimeOffset occurredAt,
        string dedupeKey,
        string source)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        ArgumentException.ThrowIfNullOrWhiteSpace(dedupeKey);

        CustomerId = customer.Id;
        Customer = customer;
        Quantity = quantity;
        OccurredAt = occurredAt;
        DedupeKey = dedupeKey;
        Source = source;
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>Number of API calls this record accounts for.</summary>
    public long Quantity { get; private set; }

    /// <summary>
    /// When the consumption happened — NOT when we wrote the row.
    /// </summary>
    /// <remarks>
    /// WHY the distinction matters: usage is attributed to a billing period by this
    /// timestamp. If a batch of calls from 23:59 on the last day of the cycle is written
    /// at 00:02 the next day (queue lag, retry, a worker that was briefly down), using
    /// the insert time bills it to the wrong period. The customer sees an overage charge
    /// for a month in which they were under quota. Entity.CreatedAt still records when
    /// we learned about it, so late-arriving usage is detectable.
    /// </remarks>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>
    /// Caller-supplied idempotency token, unique per customer.
    /// </summary>
    /// <remarks>
    /// WHY usage ingestion needs its own idempotency and cannot rely on Stripe's: the
    /// duplicate happens before Stripe is involved. Your API gateway retries a metering
    /// write after a timeout; the HTTP call actually succeeded but the response was lost.
    /// Without a dedupe key you now have two rows for one call, you report 2 to Stripe,
    /// and the customer is billed double. A unique index on (CustomerId, DedupeKey) makes
    /// the second write fail at the database instead of succeeding quietly.
    /// </remarks>
    public string DedupeKey { get; private set; }

    /// <summary>Where the usage came from, e.g. "api-gateway" or "simulator".</summary>
    public string Source { get; private set; }

    /// <summary>
    /// When this record was successfully reported to the provider for overage billing.
    /// Null means it still needs reporting; Phase 5's job selects on this column.
    /// </summary>
    public DateTimeOffset? ReportedAt { get; private set; }

    /// <summary>
    /// The provider's id for the reported usage, kept so reconciliation can prove a
    /// given local record reached Stripe rather than inferring it from a timestamp.
    /// </summary>
    public string? StripeUsageRecordId { get; private set; }

    public bool IsReported => ReportedAt is not null;

    public void MarkReported(DateTimeOffset reportedAt, string? stripeUsageRecordId)
    {
        ReportedAt = reportedAt;
        StripeUsageRecordId = stripeUsageRecordId;
    }
}
