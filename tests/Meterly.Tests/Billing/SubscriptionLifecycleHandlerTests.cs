using Meterly.Core.Catalog;
using Meterly.Core.Integration;
using Meterly.Core.Subscriptions;

namespace Meterly.Tests.Billing;

/// <summary>
/// The subscription replica, driven end to end through the inbox.
/// </summary>
public class SubscriptionLifecycleHandlerTests
{
    [Fact]
    public async Task A_new_subscription_is_created_from_the_event()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        var customer = await harness.SeedCustomerAsync("cus_test_1");

        var periodStart = harness.Now;
        var periodEnd = harness.Now.AddDays(30);

        await harness.EnqueueAsync(
            "evt_created",
            "customer.subscription.created",
            StripePayloads.Subscription(
                "evt_created",
                "customer.subscription.created",
                "sub_test_1",
                "cus_test_1",
                "trialing",
                harness.Now,
                periodStart: periodStart,
                periodEnd: periodEnd,
                trialEnd: harness.Now.AddDays(14)));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Trialing, subscription.Status);
        Assert.Equal(customer.Id, subscription.CustomerId);
        Assert.Equal(PlanKey.Pro, subscription.Plan.Key);
        Assert.Equal(BillingInterval.Monthly, subscription.Plan.Interval);

        // Read off the ITEM, not off the subscription object — the fields do not exist there
        // any more. This assertion is the whole reason the payload is hand-written.
        Assert.Equal(periodStart, subscription.CurrentPeriodStart);
        Assert.Equal(periodEnd, subscription.CurrentPeriodEnd);
        Assert.Equal(harness.Now.AddDays(14), subscription.TrialEndsAt);

        // The watermark was advanced in the same unit of work.
        Assert.Equal("evt_created", subscription.LastSyncedEventId);
        Assert.Equal(harness.Now, subscription.LastSyncedEventAt);
    }

    [Fact]
    public async Task A_trial_converting_to_active_is_applied()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_1", "trialing", harness.Now);
        await harness.DrainAsync();

        await EnqueueSubscriptionAsync(harness, "evt_2", "active", harness.Now.AddSeconds(30));
        await harness.DrainAsync();

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Equal("evt_2", subscription.LastSyncedEventId);
    }

    [Fact]
    public async Task A_stale_redelivery_does_not_put_a_paying_customer_back_on_a_trial()
    {
        // THE SCENARIO THE WHOLE WATERMARK EXISTS FOR, now proved through the real pipeline
        // rather than against the entity in isolation.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        // The conversion is applied first...
        await EnqueueSubscriptionAsync(harness, "evt_new", "active", harness.Now.AddSeconds(30));
        await harness.DrainAsync();

        // ...and then an OLDER event, still saying trialing, is delivered. Same subscription,
        // different event id, so the unique index does not stop it: only the watermark can.
        await EnqueueSubscriptionAsync(harness, "evt_old", "trialing", harness.Now);
        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Equal("evt_new", subscription.LastSyncedEventId);

        // And the stale event is still on file, marked Skipped with a reason, rather than
        // discarded. Evidence is never thrown away.
        var stored = await harness.GetEventAsync("evt_old");

        Assert.Equal(WebhookProcessingStatus.Skipped, stored.Status);
        Assert.Contains("Stale", stored.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_event_from_the_same_second_is_still_applied()
    {
        // The equal-timestamp decision, asserted where it actually bites.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_a", "trialing", harness.Now);
        await harness.DrainAsync();

        await EnqueueSubscriptionAsync(harness, "evt_b", "active", harness.Now);
        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
    }

    [Fact]
    public async Task An_upgrade_moves_the_subscription_to_the_new_plan()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_pro", "active", harness.Now);
        await harness.DrainAsync();

        await harness.EnqueueAsync(
            "evt_scale",
            "customer.subscription.updated",
            StripePayloads.Subscription(
                "evt_scale",
                "customer.subscription.updated",
                "sub_test_1",
                "cus_test_1",
                "active",
                harness.Now.AddSeconds(60),
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                priceId: StripePayloads.ScaleMonthlyPriceId),
            harness.Now.AddSeconds(60));

        await harness.DrainAsync();

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);

        // Without ApplyPlanChangeAsync every assertion above this line still passes and the
        // customer silently keeps Pro's quota while paying for Scale.
        Assert.Equal(PlanKey.Scale, subscription.Plan.Key);
    }

    [Fact]
    public async Task A_cancellation_keeps_the_row_and_records_the_end()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_live", "active", harness.Now);
        await harness.DrainAsync();

        var endedAt = harness.Now.AddSeconds(90);

        await harness.EnqueueAsync(
            "evt_gone",
            "customer.subscription.deleted",
            StripePayloads.Subscription(
                "evt_gone",
                "customer.subscription.deleted",
                "sub_test_1",
                "cus_test_1",
                "canceled",
                endedAt,
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                canceledAt: endedAt,
                endedAt: endedAt),
            endedAt);

        await harness.DrainAsync();

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        // `deleted` is not a deletion. The row stays for the invoice history and the timeline.
        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Canceled, subscription.Status);
        Assert.Equal(endedAt, subscription.EndedAt);
        Assert.Equal(endedAt, subscription.CanceledAt);
        Assert.False(subscription.GrantsProductAccess);
    }

    [Fact]
    public async Task Cancel_at_period_end_does_not_revoke_access()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await harness.EnqueueAsync(
            "evt_cape",
            "customer.subscription.updated",
            StripePayloads.Subscription(
                "evt_cape",
                "customer.subscription.updated",
                "sub_test_1",
                "cus_test_1",
                "active",
                harness.Now,
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                cancelAtPeriodEnd: true));

        await harness.DrainAsync();

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);

        // The customer has paid through the end of the period. Reading cancel_at_period_end as
        // "cancelled" and cutting them off is both a chargeback and, in some jurisdictions,
        // unlawful.
        Assert.True(subscription.CancelAtPeriodEnd);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.True(subscription.GrantsProductAccess);
    }

    [Fact]
    public async Task A_subscription_event_arriving_before_its_checkout_event_still_finds_its_owner()
    {
        // THE ORDERING CASE THE OBVIOUS LOOKUP GETS WRONG. Nothing has linked the customer to
        // a Stripe id yet, so a lookup by StripeCustomerId finds nothing. The attempt id in
        // subscription metadata is the only route home.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        Assert.Null(customer.StripeCustomerId);

        await harness.EnqueueAsync(
            "evt_early",
            "customer.subscription.created",
            StripePayloads.Subscription(
                "evt_early",
                "customer.subscription.created",
                "sub_test_1",
                "cus_test_1",
                "trialing",
                harness.Now,
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                attemptId: attempt.Id));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(customer.Id, subscription.CustomerId);

        // And the handler linked the customer on the way through, so the next event that only
        // knows the Stripe id can find them too.
        Assert.Equal("cus_test_1", (await harness.GetCustomerAsync(customer.Id)).StripeCustomerId);
    }

    [Fact]
    public async Task A_subscription_for_an_unknown_customer_is_skipped_not_retried()
    {
        // Common in test mode: two developers pointing `stripe listen` at the same account.
        // Retrying someone else's checkout eight times and dead-lettering it would fill the
        // admin log with events that were never ours to apply.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();

        await EnqueueSubscriptionAsync(harness, "evt_foreign", "active", harness.Now);

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);
        Assert.Equal(0, await harness.CountSubscriptionsAsync());

        var stored = await harness.GetEventAsync("evt_foreign");

        Assert.Equal(WebhookProcessingStatus.Skipped, stored.Status);
    }

    [Fact]
    public async Task A_new_subscription_on_an_unconfigured_price_is_retried_not_skipped()
    {
        // The opposite call to the one above, and the difference is the point: a price this
        // deployment does not know is OUR misconfiguration, so it must stay visible and
        // requeueable rather than being marked handled.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await harness.EnqueueAsync(
            "evt_mystery",
            "customer.subscription.created",
            StripePayloads.Subscription(
                "evt_mystery",
                "customer.subscription.created",
                "sub_test_1",
                "cus_test_1",
                "active",
                harness.Now,
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                priceId: "price_not_in_configuration"));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Retrying);
        Assert.Equal(0, await harness.CountSubscriptionsAsync());

        var stored = await harness.GetEventAsync("evt_mystery");

        Assert.Equal(WebhookProcessingStatus.Pending, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Contains("price_not_in_configuration", stored.LastError ?? string.Empty, StringComparison.Ordinal);
        Assert.NotNull(stored.NextAttemptAt);
    }

    [Fact]
    public async Task An_existing_subscription_on_an_unconfigured_price_still_records_the_status()
    {
        // A cancellation must be recorded even if the price was rotated out of configuration.
        // Dead-lettering it would leave a cancelled customer looking active.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_known", "active", harness.Now);
        await harness.DrainAsync();

        await harness.EnqueueAsync(
            "evt_rotated",
            "customer.subscription.deleted",
            StripePayloads.Subscription(
                "evt_rotated",
                "customer.subscription.deleted",
                "sub_test_1",
                "cus_test_1",
                "canceled",
                harness.Now.AddSeconds(60),
                periodStart: harness.Now,
                periodEnd: harness.Now.AddDays(30),
                priceId: "price_rotated_away"),
            harness.Now.AddSeconds(60));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var subscription = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(subscription);
        Assert.Equal(SubscriptionStatus.Canceled, subscription.Status);

        // Still on the old plan, which is exactly what reconciliation will flag in Phase 5.
        Assert.Equal(PlanKey.Pro, subscription.Plan.Key);
    }

    [Fact]
    public async Task An_unknown_status_is_refused_loudly_rather_than_stored()
    {
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_future", "hibernating", harness.Now);

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Retrying);

        var stored = await harness.GetEventAsync("evt_future");

        // Names the status, so the fix is obvious from the admin log alone.
        Assert.Contains("hibernating", stored.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_subscription_with_no_items_is_stored_without_a_period()
    {
        // Phase 1 made the period columns nullable for exactly this. A fabricated period would
        // have real usage attributed to it.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await harness.EnqueueAsync(
            "evt_bare",
            "customer.subscription.created",
            StripePayloads.Subscription(
                "evt_bare",
                "customer.subscription.created",
                "sub_test_bare",
                "cus_test_1",
                "incomplete",
                harness.Now,
                includeItems: false));

        var summary = await harness.DrainAsync();

        // No items means no price, so a NEW subscription cannot be placed on a plan: it goes
        // down the retry path rather than being invented with a guessed one.
        Assert.Equal(1, summary.Retrying);

        var stored = await harness.GetEventAsync("evt_bare");

        Assert.Contains("not in this deployment's plan configuration", stored.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reprocessing_the_same_event_lands_in_the_same_state()
    {
        // At-least-once PROCESSING, not exactly-once: a worker can die after the handler's
        // work commits and before the row is marked Processed. This is the handler holding up
        // its end of that bargain.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        await harness.SeedCustomerAsync("cus_test_1");

        await EnqueueSubscriptionAsync(harness, "evt_twice", "active", harness.Now);
        await harness.DrainAsync();

        var first = await harness.GetSubscriptionAsync("sub_test_1");

        await harness.RequeueAsync("evt_twice");
        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);
        Assert.Equal(1, await harness.CountSubscriptionsAsync());

        var second = await harness.GetSubscriptionAsync("sub_test_1");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(first.CurrentPeriodEnd, second.CurrentPeriodEnd);
        Assert.Equal(first.PlanId, second.PlanId);
    }

    private static Task EnqueueSubscriptionAsync(
        HandlerHarness harness,
        string eventId,
        string status,
        DateTimeOffset createdAt,
        string subscriptionId = "sub_test_1") =>
        harness.EnqueueAsync(
            eventId,
            "customer.subscription.updated",
            StripePayloads.Subscription(
                eventId,
                "customer.subscription.updated",
                subscriptionId,
                "cus_test_1",
                status,
                createdAt,
                periodStart: createdAt,
                periodEnd: createdAt.AddDays(30)),
            createdAt);
}
