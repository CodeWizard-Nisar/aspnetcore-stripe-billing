using Meterly.Core.Catalog;
using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Subscriptions;

/// <summary>
/// A local replica of a provider subscription. Implements <see cref="IExternallySynced"/>
/// because Stripe, not Meterly, owns the truth about this row.
/// </summary>
public class Subscription : Entity, IExternallySynced
{
    private Subscription()
    {
        StripeSubscriptionId = string.Empty;
    }

    public Subscription(
        Customer customer,
        Plan plan,
        string stripeSubscriptionId,
        SubscriptionStatus status)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(stripeSubscriptionId);

        CustomerId = customer.Id;
        Customer = customer;
        PlanId = plan.Id;
        Plan = plan;
        StripeSubscriptionId = stripeSubscriptionId;
        Status = status;

        customer.AddSubscription(this);
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>
    /// The plan this subscription is currently on. Changes on upgrade/downgrade, and
    /// the change is what drives proration in Phase 4.
    /// </summary>
    public Guid PlanId { get; private set; }

    public Plan Plan { get; private set; } = null!;

    /// <summary>Provider id, e.g. "sub_1QxYz...". Unique.</summary>
    public string StripeSubscriptionId { get; private set; }

    public SubscriptionStatus Status { get; private set; }

    /// <summary>
    /// Current cycle bounds, as reported by the provider.
    /// </summary>
    /// <remarks>
    /// WHY these are nullable: a subscription in `incomplete` has never had a period,
    /// and more importantly, recent Stripe API versions moved `current_period_end` off
    /// the subscription object and onto its items. Code that assumes the field is always
    /// present on the parent breaks on an API-version bump. Nullable here forces the
    /// mapping layer in Phase 3 to decide, explicitly, what to do when it is absent.
    /// </remarks>
    public DateTimeOffset? CurrentPeriodStart { get; private set; }

    public DateTimeOffset? CurrentPeriodEnd { get; private set; }

    public DateTimeOffset? TrialEndsAt { get; private set; }

    /// <summary>
    /// True when the customer has cancelled but the paid period has not elapsed yet.
    /// </summary>
    /// <remarks>
    /// WHY this is not the same as Status == Canceled, and why conflating them is a
    /// classic bug: a customer who cancels on day 3 of a monthly cycle has already paid
    /// through day 30. Stripe keeps the status `active` with
    /// `cancel_at_period_end = true`. If you read that as cancelled and revoke access
    /// immediately, you have taken a month's money and withdrawn the service — which is
    /// both a chargeback and, depending on where you trade, unlawful.
    /// </remarks>
    public bool CancelAtPeriodEnd { get; private set; }

    public DateTimeOffset? CanceledAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>
    /// Set when Stripe tells us a payment needs customer action (3DS). Phase 4 uses it
    /// to show "confirm your payment" instead of a generic failure.
    /// </summary>
    public bool RequiresAction { get; private set; }

    // --- IExternallySynced -------------------------------------------------------

    public DateTimeOffset? LastSyncedEventAt { get; private set; }

    public string? LastSyncedEventId { get; private set; }

    /// <summary>
    /// Whether an event created at <paramref name="eventCreatedAt"/> is new enough to apply.
    /// </summary>
    /// <remarks>
    /// THE EQUAL CASE IS THE WHOLE DECISION, so here is the reasoning rather than just the
    /// operator.
    ///
    /// Stripe's `created` is second-granularity. Two genuinely different events routinely
    /// share a timestamp — a trial converting emits `customer.subscription.updated` and
    /// `invoice.paid` in the same second, and that is the normal case, not a rare one. So the
    /// operator decides which of two failures we accept:
    ///
    ///   REJECT equal (>)  — the second event of any same-second pair is silently dropped and
    ///                       never applied. The subscription stays on the first event's view
    ///                       of the world. Nothing in the system corrects this, nothing logs
    ///                       an error, and the row is simply wrong until a human notices.
    ///
    ///   ACCEPT equal (>=) — a redelivery of an already-applied event is applied again.
    ///
    /// The second risk is already covered, twice:
    ///
    ///   1. A redelivery never gets this far. The unique index on WebhookEvent.StripeEventId
    ///      means the second delivery of the same event id fails its INSERT, and the endpoint
    ///      answers 200 without ever queueing it for processing. The only way one event is
    ///      applied twice is a worker dying after the handler committed but before the row was
    ///      marked Processed — rare, and the price of at-least-once processing.
    ///
    ///   2. Even then it is harmless, because what gets applied is a SNAPSHOT, not a delta.
    ///      ApplyProviderSnapshot assigns every provider-owned field from the event's copy of
    ///      the object. Running it twice lands in exactly the state running it once does. If
    ///      this method ever guarded an incrementing or appending operation, that would no
    ///      longer hold and this comparison would have to be revisited.
    ///
    /// The first risk is covered by nothing at all. So: accept equal.
    /// </remarks>
    public bool ShouldApply(DateTimeOffset eventCreatedAt)
        => LastSyncedEventAt is not { } lastSyncedAt || eventCreatedAt >= lastSyncedAt;

    public void MarkSynced(string eventId, DateTimeOffset eventCreatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);

        LastSyncedEventId = eventId;
        LastSyncedEventAt = eventCreatedAt;
    }

    // --- state transitions -------------------------------------------------------

    /// <summary>
    /// Applies a snapshot of provider-owned fields.
    /// </summary>
    /// <remarks>
    /// WHY one wide "apply the snapshot" method rather than SetStatus / SetPeriod /
    /// SetTrialEnd called individually from the webhook handler: a Stripe event carries
    /// the whole object, and the fields are mutually consistent *as a set*. Applying
    /// them one at a time leaves windows where the status says Active but the period
    /// still belongs to the trial, and if the handler throws between two setters, the
    /// row is permanently half-updated. A snapshot is applied or it is not.
    ///
    /// WHY the parameters are primitives rather than a Stripe.Subscription: that is the
    /// boundary. The translation from provider DTO to these arguments happens in
    /// Meterly.Billing, where an API-version change is one mapping function to fix.
    /// </remarks>
    public void ApplyProviderSnapshot(
        SubscriptionStatus status,
        DateTimeOffset? currentPeriodStart,
        DateTimeOffset? currentPeriodEnd,
        DateTimeOffset? trialEndsAt,
        bool cancelAtPeriodEnd,
        DateTimeOffset? canceledAt,
        DateTimeOffset? endedAt)
    {
        Status = status;
        CurrentPeriodStart = currentPeriodStart;
        CurrentPeriodEnd = currentPeriodEnd;
        TrialEndsAt = trialEndsAt;
        CancelAtPeriodEnd = cancelAtPeriodEnd;
        CanceledAt = canceledAt;
        EndedAt = endedAt;
    }

    /// <summary>Moves this subscription to a different plan (upgrade, downgrade, interval switch).</summary>
    public void ChangePlan(Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        PlanId = plan.Id;
        Plan = plan;
    }

    public void SetRequiresAction(bool requiresAction) => RequiresAction = requiresAction;

    /// <summary>
    /// The billing period usage should be attributed to, if the provider has told us one.
    /// </summary>
    public BillingPeriod? CurrentBillingPeriod =>
        CurrentPeriodStart is { } start && CurrentPeriodEnd is { } end && end > start
            ? new BillingPeriod(start, end)
            : null;

    public bool GrantsProductAccess => Status.GrantsProductAccess();
}
