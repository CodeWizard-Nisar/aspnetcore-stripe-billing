using Meterly.Core.Subscriptions;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Everything Meterly needs from a Stripe subscription object, as primitives.
/// </summary>
/// <remarks>
/// WHY THIS TYPE EXISTS rather than passing <c>Stripe.Subscription</c> into the handler's
/// logic: this is the boundary. Core may not see Stripe types, and the translation has to
/// happen somewhere — doing it in one mapping function means an API change is one file to
/// fix, with one set of tests over it, instead of a field access scattered through handlers.
///
/// It is also the only place that knows Stripe's status vocabulary as strings. Past this
/// point the status is an enum, and an unrecognised one has already failed loudly.
/// </remarks>
/// <param name="PriceId">
/// The price the subscription is on, used to find the local Plan. Nullable because a
/// subscription with no items is a shape Stripe permits and we must not crash on.
/// </param>
/// <param name="AttemptId">
/// Our own checkout attempt id, read back out of subscription metadata. This is how a
/// subscription event finds its owner when it arrives BEFORE the checkout session event that
/// would have linked the customer — which happens, because delivery order is not guaranteed.
/// </param>
public sealed record StripeSubscriptionSnapshot(
    string StripeSubscriptionId,
    string? StripeCustomerId,
    SubscriptionStatus Status,
    DateTimeOffset? CurrentPeriodStart,
    DateTimeOffset? CurrentPeriodEnd,
    DateTimeOffset? TrialEndsAt,
    bool CancelAtPeriodEnd,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? EndedAt,
    string? PriceId,
    Guid? AttemptId);
