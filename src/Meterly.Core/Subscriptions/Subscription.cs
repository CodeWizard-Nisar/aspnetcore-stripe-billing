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

    // TODO(nisar): implement ShouldApply.
    //
    // Hint: return true when this entity has never had a provider event applied
    // (LastSyncedEventAt is null), otherwise compare timestamps. The decision that
    // actually requires thought is the EQUALS case: Stripe's `created` is
    // second-granularity, so two genuinely different events can share a timestamp —
    // for example `customer.subscription.updated` and `invoice.paid` emitted in the
    // same second when a trial converts. If you reject equal timestamps you will drop
    // the second one and never apply the conversion. If you accept them you re-apply
    // on a duplicate delivery of the first. Work out which of those two risks is
    // already covered elsewhere in the design (look at the unique constraint on
    // WebhookEvent.StripeEventId) and let that decide the comparison operator.
    // Write a sentence of justification in the comment — the reasoning is the point,
    // not the operator.
    public bool ShouldApply(DateTimeOffset eventCreatedAt)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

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
