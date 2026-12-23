using Meterly.Core.Subscriptions;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Maps a provider subscription object onto <see cref="StripeSubscriptionSnapshot"/>.
/// </summary>
public static class StripeSubscriptionMapper
{
    /// <summary>Metadata key written by the checkout gateway in Phase 2.</summary>
    public const string AttemptIdMetadataKey = "meterly_attempt_id";

    public static StripeSubscriptionSnapshot Map(Stripe.Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        if (string.IsNullOrWhiteSpace(subscription.Id))
        {
            throw new InvalidOperationException(
                "The subscription object in this event has no id, so there is nothing to key a " +
                "local row on.");
        }

        var (periodStart, periodEnd, priceId) = ReadItem(subscription);

        return new StripeSubscriptionSnapshot(
            StripeSubscriptionId: subscription.Id,
            StripeCustomerId: subscription.CustomerId,
            Status: ParseStatus(subscription.Status, subscription.Id),
            CurrentPeriodStart: ToUtc(periodStart),
            CurrentPeriodEnd: ToUtc(periodEnd),
            TrialEndsAt: ToUtc(subscription.TrialEnd),
            CancelAtPeriodEnd: subscription.CancelAtPeriodEnd,
            CanceledAt: ToUtc(subscription.CanceledAt),
            EndedAt: ToUtc(subscription.EndedAt),
            PriceId: priceId,
            AttemptId: ReadAttemptId(subscription));
    }

    /// <summary>
    /// Reads the current period and the price from the subscription's first item.
    /// </summary>
    /// <remarks>
    /// THIS IS THE API CHANGE Phase 1 wrote a comment about and this is where it lands:
    /// `current_period_start` and `current_period_end` are NOT on the subscription object any
    /// more. Recent API versions moved them onto subscription ITEMS, and Stripe.net 53 has no
    /// such properties on <c>Stripe.Subscription</c> at all — code written against the old
    /// shape does not return wrong data, it does not compile.
    ///
    /// Which is the good outcome. The bad version of this change is a field that still exists
    /// and silently returns null, giving you a subscription whose billing period is unknown
    /// and a usage meter with nothing to attribute calls to.
    ///
    /// WHY THE FIRST ITEM: Meterly sells one price per subscription, so there is exactly one.
    /// A multi-item subscription can legitimately have items on different periods, and taking
    /// the first would be a quiet guess — so the count is logged by the caller rather than
    /// ignored here. If Meterly ever sells add-ons, this is the function that has to change.
    ///
    /// WHERE THE NULLS ACTUALLY COME FROM, which is narrower than it looks: Stripe.net types
    /// an item's CurrentPeriodStart as a non-nullable DateTime, so a null in that position
    /// does not map to a null period — it fails while parsing. The nullable columns Phase 1
    /// created are reached by a subscription with no ITEMS, not by an item with no period.
    /// Either way the mapping must not invent a period: a fabricated one would have real usage
    /// attributed to it.
    /// </remarks>
    private static (DateTime? Start, DateTime? End, string? PriceId) ReadItem(Stripe.Subscription subscription)
    {
        var item = subscription.Items?.Data?.FirstOrDefault();

        return item is null
            ? (null, null, null)
            : (item.CurrentPeriodStart, item.CurrentPeriodEnd, item.Price?.Id);
    }

    /// <summary>How many items the subscription carries, for the caller to log.</summary>
    public static int CountItems(Stripe.Subscription subscription) =>
        subscription.Items?.Data?.Count ?? 0;

    /// <summary>
    /// Parses Stripe's status string into the domain enum.
    /// </summary>
    /// <remarks>
    /// THROWS ON AN UNKNOWN STATUS, which is the whole reason the enum exists. Stripe can add
    /// a status in a future API version; if that string were stored as-is it would flow into
    /// the database and quietly fall through every `switch` in the application — including
    /// GrantsProductAccess, where the default answer decides whether a customer gets the
    /// product free or is locked out of something they paid for.
    ///
    /// Failing here instead makes that arrive as a dead-lettered inbox row naming the status,
    /// with the event's bytes still on file. One known place, one obvious fix.
    /// </remarks>
    private static SubscriptionStatus ParseStatus(string? status, string subscriptionId) => status switch
    {
        "trialing" => SubscriptionStatus.Trialing,
        "active" => SubscriptionStatus.Active,
        "past_due" => SubscriptionStatus.PastDue,
        "unpaid" => SubscriptionStatus.Unpaid,
        "incomplete" => SubscriptionStatus.Incomplete,
        "incomplete_expired" => SubscriptionStatus.IncompleteExpired,
        "canceled" => SubscriptionStatus.Canceled,
        "paused" => SubscriptionStatus.Paused,
        _ => throw new InvalidOperationException(
            $"Subscription {subscriptionId} reports status '{status}', which this build does not " +
            "recognise. Add it to SubscriptionStatus and decide — explicitly — whether it grants " +
            "product access, then requeue this event."),
    };

    private static Guid? ReadAttemptId(Stripe.Subscription subscription)
    {
        // TryParse rather than Parse: metadata is editable by anyone with dashboard access,
        // and a subscription created by hand has no Meterly metadata at all. Neither is an
        // error — the handler has other ways to find the owner.
        if (subscription.Metadata is not null
            && subscription.Metadata.TryGetValue(AttemptIdMetadataKey, out var raw)
            && Guid.TryParse(raw, out var attemptId))
        {
            return attemptId;
        }

        return null;
    }

    /// <summary>
    /// Converts Stripe.net's <see cref="DateTime"/> to a <see cref="DateTimeOffset"/>.
    /// </summary>
    /// <remarks>
    /// SpecifyKind is not decoration. Stripe.net deserialises Unix timestamps into DateTime
    /// values that are UTC in fact; if the Kind arrives as Unspecified, the DateTimeOffset
    /// constructor applies the SERVER's local offset instead — so the same event maps to a
    /// different instant depending on which machine processed it, and trial end dates drift
    /// by hours between a developer's laptop and production.
    /// </remarks>
    private static DateTimeOffset? ToUtc(DateTime? value) =>
        value is { } instant
            ? new DateTimeOffset(DateTime.SpecifyKind(instant, DateTimeKind.Utc))
            : null;
}
