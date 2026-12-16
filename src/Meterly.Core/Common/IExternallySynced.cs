namespace Meterly.Core.Common;

/// <summary>
/// Implemented by entities that are a local replica of state owned by the billing
/// provider, rather than state Meterly decided for itself.
/// </summary>
/// <remarks>
/// This interface is the single most important idea in the whole data model, so it is
/// worth being blunt about what it means.
///
/// A <see cref="Usage.UsageRecord"/> is a fact we observed: a customer made an API call
/// at a point in time. Nobody else can contradict it. A <see cref="Subscriptions.Subscription"/>
/// is NOT like that. Stripe owns it. Our row is a cache of what Stripe last told us,
/// and that telling arrives as webhooks which are:
///
///   - duplicated (Stripe retries any non-2xx for up to 3 days)
///   - out of order (delivery is concurrent; there is no sequence number)
///   - occasionally lost (your endpoint was down past the retry window)
///
/// The naive replica does last-write-wins: whatever webhook arrived most recently
/// clobbers the row. That is wrong, and it is wrong in the direction that costs money.
/// Consider a trial converting: Stripe emits `customer.subscription.updated` moving
/// trialing -> active, and separately `invoice.paid`. If a *retry* of an older
/// `subscription.updated` carrying status `trialing` lands after the newer one, a
/// last-write-wins replica puts a paying customer back on a trial. They now get the
/// product free until someone notices.
///
/// The defence is a high-water mark. Every provider event carries a `created`
/// timestamp. We record the timestamp of the newest event we have applied to this
/// entity, and we refuse to apply anything older. The event is still stored in the
/// inbox (we never throw away evidence) — it is simply not *applied*.
///
/// Phase 3 builds the dispatcher that enforces this. Phase 1 just makes sure every
/// replica entity carries the field, because adding a watermark column to a table with
/// a million live subscription rows, after the fact, with no idea what the correct
/// backfill value is, is genuinely unpleasant.
/// </remarks>
public interface IExternallySynced
{
    /// <summary>
    /// The <c>created</c> timestamp of the newest provider event already applied to this
    /// entity, or <see langword="null"/> if no provider event has been applied yet.
    /// </summary>
    DateTimeOffset? LastSyncedEventAt { get; }

    /// <summary>
    /// The provider event id that last moved this entity. Stored for the admin timeline:
    /// when a support engineer asks "why does this row say past_due", the answer should
    /// be a clickable event id, not a shrug.
    /// </summary>
    string? LastSyncedEventId { get; }

    /// <summary>
    /// Returns <see langword="true"/> if an event created at <paramref name="eventCreatedAt"/>
    /// is new enough to apply to this entity.
    /// </summary>
    bool ShouldApply(DateTimeOffset eventCreatedAt);

    /// <summary>Advances the high-water mark after an event has been applied.</summary>
    void MarkSynced(string eventId, DateTimeOffset eventCreatedAt);
}
