using Meterly.Core.Catalog;
using Meterly.Core.Customers;
using Meterly.Core.Subscriptions;

namespace Meterly.Tests.Domain;

/// <summary>
/// The spec for TODO(nisar) in <see cref="Subscription.ShouldApply"/> — the out-of-order
/// defence. This is the test that will matter most in Phase 3.
/// </summary>
public class SubscriptionOrderingTests
{
    private static readonly DateTimeOffset T0 = new(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);

    private static Subscription NewSubscription()
    {
        var customer = new Customer("dev@example.com", "Dev");
        var plan = PlanCatalog.Require(PlanKey.Pro, BillingInterval.Monthly).ToPlan();

        return new Subscription(customer, plan, "sub_test_123", SubscriptionStatus.Trialing);
    }

    [Fact]
    public void A_subscription_that_has_never_synced_accepts_anything()
    {
        var subscription = NewSubscription();

        Assert.True(subscription.ShouldApply(T0));

        // Including an event from the past, because with no watermark there is nothing to
        // compare against and refusing would strand the first event forever.
        Assert.True(subscription.ShouldApply(T0.AddYears(-1)));
    }

    [Fact]
    public void A_newer_event_is_applied()
    {
        var subscription = NewSubscription();
        subscription.MarkSynced("evt_1", T0);

        Assert.True(subscription.ShouldApply(T0.AddSeconds(30)));
    }

    [Fact]
    public void A_stale_event_is_refused()
    {
        // THE SCENARIO THIS WHOLE MECHANISM EXISTS FOR.
        //
        // A trial converts: `customer.subscription.updated` (trialing -> active) is
        // created at T0+30 and applied. Then Stripe RETRIES an earlier delivery of
        // `customer.subscription.updated` created at T0, which still says `trialing`.
        //
        // Without this guard, last-write-wins puts a paying customer back on a trial, and
        // they get the product free until a human notices. The event is still stored in
        // the inbox — we never discard evidence — it is just not applied.
        var subscription = NewSubscription();
        subscription.MarkSynced("evt_2", T0.AddSeconds(30));

        Assert.False(subscription.ShouldApply(T0));
    }

    [Fact]
    public void An_event_from_the_same_second_is_applied()
    {
        // DECIDED: accept equal timestamps.
        //
        // Stripe's `created` is second-granularity, so a trial conversion emits
        // `customer.subscription.updated` and `invoice.paid` in the SAME second. That is the
        // normal case, not a rare one.
        //
        //   Reject equal -> the second event of every same-second pair is dropped, silently,
        //                   forever. Nothing corrects it and nothing logs it.
        //   Accept equal -> a redelivery of an applied event is applied again.
        //
        // The second risk is already covered twice over: the unique index on
        // WebhookEvent.StripeEventId means a redelivery is never queued for processing at
        // all, and what gets applied is a SNAPSHOT rather than a delta, so applying it twice
        // lands in the same state as applying it once. The first risk is covered by nothing.
        //
        // This reasoning depends on ApplyProviderSnapshot staying a snapshot. The day this
        // guard protects an increment or an append, the operator has to be revisited.
        var subscription = NewSubscription();
        subscription.MarkSynced("evt_3", T0);

        Assert.True(subscription.ShouldApply(T0));
    }

    [Fact]
    public void Applying_the_same_snapshot_twice_lands_in_the_same_state()
    {
        // The assumption the operator above rests on, made explicit so it fails loudly if
        // ApplyProviderSnapshot ever stops being a pure snapshot.
        var subscription = NewSubscription();
        var periodStart = T0;
        var periodEnd = T0.AddDays(30);

        void Apply() => subscription.ApplyProviderSnapshot(
            SubscriptionStatus.Active,
            periodStart,
            periodEnd,
            trialEndsAt: null,
            cancelAtPeriodEnd: false,
            canceledAt: null,
            endedAt: null);

        Apply();
        var afterOnce = (subscription.Status, subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd,
            subscription.TrialEndsAt, subscription.CancelAtPeriodEnd, subscription.CanceledAt, subscription.EndedAt);

        Apply();
        var afterTwice = (subscription.Status, subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd,
            subscription.TrialEndsAt, subscription.CancelAtPeriodEnd, subscription.CanceledAt, subscription.EndedAt);

        Assert.Equal(afterOnce, afterTwice);
    }

    [Fact]
    public void MarkSynced_records_both_the_id_and_the_timestamp()
    {
        // Passes already. The event id is stored so the admin timeline can answer "why
        // does this row say past_due?" with a clickable id rather than a shrug.
        var subscription = NewSubscription();

        subscription.MarkSynced("evt_abc", T0);

        Assert.Equal("evt_abc", subscription.LastSyncedEventId);
        Assert.Equal(T0, subscription.LastSyncedEventAt);
    }
}
