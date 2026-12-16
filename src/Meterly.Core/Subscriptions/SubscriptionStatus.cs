namespace Meterly.Core.Subscriptions;

/// <summary>
/// Mirrors the provider's subscription status vocabulary.
/// </summary>
/// <remarks>
/// WHY mirror their vocabulary instead of inventing our own simpler one (Active /
/// Inactive): the distinctions Stripe draws are the ones that have operational meaning,
/// and collapsing them destroys information you need later.
///
/// `past_due` and `unpaid` both mean "has not paid", but `past_due` means Stripe is
/// still retrying the invoice and the customer can probably be recovered by a dunning
/// email, whereas `unpaid` means retries are exhausted. Those deserve different
/// treatment from the Worker in Phase 4, and a boolean cannot express the difference.
/// Likewise `incomplete` (checkout started, first payment never confirmed — often a
/// dropped 3DS challenge) versus `incomplete_expired` (the 23-hour window closed and
/// this subscription will never activate).
///
/// WHY it is still our enum rather than Stripe's string: parsing at the boundary means
/// an unrecognised status from a future API version fails loudly in one known place,
/// instead of flowing into the database as a string that no `switch` handles.
/// </remarks>
public enum SubscriptionStatus
{
    /// <summary>Local-only placeholder: a checkout session exists but nothing is confirmed.</summary>
    Pending = 0,

    /// <summary>In a free trial. No payment has been taken yet.</summary>
    Trialing = 1,

    /// <summary>Paid and current.</summary>
    Active = 2,

    /// <summary>An invoice payment failed and Stripe is still retrying. Recoverable.</summary>
    PastDue = 3,

    /// <summary>Retries exhausted. Effectively dead but not yet cancelled.</summary>
    Unpaid = 4,

    /// <summary>First payment never completed — commonly an abandoned 3DS challenge.</summary>
    Incomplete = 5,

    /// <summary>The window to complete the first payment closed. Terminal.</summary>
    IncompleteExpired = 6,

    /// <summary>Cancelled, either immediately or at period end. Terminal.</summary>
    Canceled = 7,

    /// <summary>Paused by a pause-collection setting. Rare, but real.</summary>
    Paused = 8,
}

public static class SubscriptionStatusExtensions
{
    /// <summary>
    /// Whether this status represents a subscription that still exists as far as billing
    /// is concerned — including ones in trouble.
    /// </summary>
    public static bool IsLive(this SubscriptionStatus status) => status
        is SubscriptionStatus.Trialing
        or SubscriptionStatus.Active
        or SubscriptionStatus.PastDue
        or SubscriptionStatus.Unpaid
        or SubscriptionStatus.Paused;

    /// <summary>
    /// Whether the customer should be able to use the paid product right now.
    /// </summary>
    /// <remarks>
    /// WHY PastDue grants access and Unpaid does not: cutting a customer off the instant
    /// one card charge fails is a fast way to lose customers over an expired card, and
    /// Stripe is still actively retrying during past_due. Once retries are exhausted
    /// (unpaid) the signal is no longer "a payment glitched", it is "this is not getting
    /// paid". This single line is a commercial policy decision wearing a boolean's
    /// clothing — which is exactly why it belongs in Core, under test, rather than
    /// scattered across controllers as `if (status != "active")`.
    /// </remarks>
    public static bool GrantsProductAccess(this SubscriptionStatus status) => status
        is SubscriptionStatus.Trialing
        or SubscriptionStatus.Active
        or SubscriptionStatus.PastDue;
}
