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

    [Fact(Skip = "TODO(nisar): implement Subscription.ShouldApply.")]
    public void A_subscription_that_has_never_synced_accepts_anything()
    {
        var subscription = NewSubscription();

        Assert.True(subscription.ShouldApply(T0));

        // Including an event from the past, because with no watermark there is nothing to
        // compare against and refusing would strand the first event forever.
        Assert.True(subscription.ShouldApply(T0.AddYears(-1)));
    }

    [Fact(Skip = "TODO(nisar): implement Subscription.ShouldApply.")]
    public void A_newer_event_is_applied()
    {
        var subscription = NewSubscription();
        subscription.MarkSynced("evt_1", T0);

        Assert.True(subscription.ShouldApply(T0.AddSeconds(30)));
    }

    [Fact(Skip = "TODO(nisar): implement Subscription.ShouldApply.")]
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

    [Fact(Skip = "TODO(nisar): decide the equal-timestamp case, then assert it here.")]
    public void Two_events_created_in_the_same_second_are_your_design_decision()
    {
        // Stripe's `created` is second-granularity, so a trial conversion can emit
        // `customer.subscription.updated` and `invoice.paid` with identical timestamps.
        //
        //   Reject equal  -> you drop the second event and never apply the conversion.
        //   Accept equal  -> a duplicate delivery of the first event is re-applied.
        //
        // One of those risks is already handled elsewhere in the design. Find it (look at
        // the unique index on WebhookEvent.StripeEventId and at what the endpoint does
        // when it fires), then choose the comparison operator and assert it.
        var subscription = NewSubscription();
        subscription.MarkSynced("evt_3", T0);

        Assert.Fail("Assert your chosen equal-timestamp behaviour, and say why in a comment.");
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
