using Meterly.Billing.Catalog;
using Meterly.Billing.Webhooks;
using Meterly.Core.Catalog;
using Meterly.Core.Integration;
using Meterly.Core.Subscriptions;

namespace Meterly.Tests.Billing;

/// <summary>
/// The provider-to-domain boundary, tested directly.
/// </summary>
/// <remarks>
/// The handler tests prove the pipeline. These prove the mapping, which is where an API
/// version change lands — and they are cheap enough to cover every status, which a pipeline
/// test is not.
/// </remarks>
public class StripeSubscriptionMapperTests
{
    private static readonly DateTimeOffset Now = FixedTimeProvider.DefaultNow;

    [Theory]
    [InlineData("trialing", SubscriptionStatus.Trialing)]
    [InlineData("active", SubscriptionStatus.Active)]
    [InlineData("past_due", SubscriptionStatus.PastDue)]
    [InlineData("unpaid", SubscriptionStatus.Unpaid)]
    [InlineData("incomplete", SubscriptionStatus.Incomplete)]
    [InlineData("incomplete_expired", SubscriptionStatus.IncompleteExpired)]
    [InlineData("canceled", SubscriptionStatus.Canceled)]
    [InlineData("paused", SubscriptionStatus.Paused)]
    public void Every_status_stripe_sends_maps_to_the_domain_enum(string stripeStatus, SubscriptionStatus expected)
    {
        var snapshot = Map(stripeStatus);

        Assert.Equal(expected, snapshot.Status);
    }

    [Theory]
    [InlineData("hibernating")]
    [InlineData("ACTIVE")]
    [InlineData("")]
    public void An_unrecognised_status_throws_rather_than_defaulting(string stripeStatus)
    {
        // Defaulting is the dangerous outcome: an unhandled status falling through to a
        // default would decide, by accident, whether a customer gets the product free or is
        // locked out of something they paid for.
        var exception = Assert.Throws<InvalidOperationException>(() => Map(stripeStatus));

        Assert.Contains(stripeStatus, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Timestamps_are_mapped_as_utc_and_not_as_server_local_time()
    {
        // If the DateTime's Kind arrives as Unspecified, the DateTimeOffset constructor applies
        // the SERVER's offset — so the same event maps to a different instant depending on the
        // machine, and trial end dates drift by hours between a laptop and production.
        var trialEnd = Now.AddDays(14);
        var snapshot = Map("trialing", trialEnd: trialEnd);

        Assert.Equal(trialEnd, snapshot.TrialEndsAt);
        Assert.Equal(TimeSpan.Zero, snapshot.TrialEndsAt!.Value.Offset);
    }

    [Fact]
    public void The_period_is_read_off_the_item_not_off_the_subscription()
    {
        var start = Now;
        var end = Now.AddDays(30);

        var snapshot = Map("active", periodStart: start, periodEnd: end);

        Assert.Equal(start, snapshot.CurrentPeriodStart);
        Assert.Equal(end, snapshot.CurrentPeriodEnd);
        Assert.Equal(StripePayloads.ProMonthlyPriceId, snapshot.PriceId);
    }

    [Fact]
    public void A_subscription_with_no_items_yields_no_period_and_no_price()
    {
        var snapshot = Map("incomplete", includeItems: false);

        Assert.Null(snapshot.CurrentPeriodStart);
        Assert.Null(snapshot.CurrentPeriodEnd);
        Assert.Null(snapshot.PriceId);
    }

    [Fact]
    public void The_checkout_attempt_id_is_read_back_out_of_metadata()
    {
        var attemptId = Guid.NewGuid();

        Assert.Equal(attemptId, Map("trialing", attemptId: attemptId).AttemptId);
        Assert.Null(Map("trialing").AttemptId);
    }

    private static StripeSubscriptionSnapshot Map(
        string status,
        DateTimeOffset? periodStart = null,
        DateTimeOffset? periodEnd = null,
        DateTimeOffset? trialEnd = null,
        Guid? attemptId = null,
        bool includeItems = true)
    {
        var payload = StripePayloads.Subscription(
            "evt_map",
            "customer.subscription.updated",
            "sub_map",
            "cus_map",
            status,
            Now,
            periodStart: periodStart ?? (includeItems ? Now : null),
            periodEnd: periodEnd ?? (includeItems ? Now.AddDays(30) : null),
            trialEnd: trialEnd,
            attemptId: attemptId,
            includeItems: includeItems);

        var inboxEvent = new WebhookEvent(
            stripeEventId: "evt_map",
            eventType: "customer.subscription.updated",
            payload: payload,
            eventCreatedAt: Now,
            receivedAt: Now,
            apiVersion: "2025-10-29.clover",
            isLiveMode: false);

        return StripeSubscriptionMapper.Map(
            StripeEventPayloadReader.Read<Stripe.Subscription>(inboxEvent));
    }
}

/// <summary>
/// The reverse price lookup the webhook path depends on.
/// </summary>
public class PlanCataloguePriceLookupTests
{
    private static PlanCatalogue Catalogue() => new()
    {
        Prices =
        {
            ["pro-monthly"] = StripePayloads.ProMonthlyPriceId,
            ["scale-monthly"] = StripePayloads.ScaleMonthlyPriceId,
            // Free must never resolve, whatever appsettings says: there is deliberately no
            // Stripe subscription behind it.
            ["free-monthly"] = "price_test_free_should_never_resolve",
        },
    };

    [Fact]
    public void A_configured_price_resolves_to_its_plan()
    {
        var plan = Catalogue().ResolveByPriceId(StripePayloads.ScaleMonthlyPriceId);

        Assert.NotNull(plan);
        Assert.Equal(PlanKey.Scale, plan.Key);
        Assert.Equal(BillingInterval.Monthly, plan.Interval);
    }

    [Theory]
    [InlineData("price_not_configured")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unconfigured_price_resolves_to_null_rather_than_throwing(string? priceId)
    {
        // Null, not an exception: an unknown price id is not a caller's mistake, and the
        // handler's response differs by case — it cannot create a row without a plan, but it
        // can still record a cancellation on one that exists.
        Assert.Null(Catalogue().ResolveByPriceId(priceId));
    }

    [Fact]
    public void A_price_mapped_to_a_plan_that_is_not_purchasable_does_not_resolve()
    {
        // Routed back through Resolve, so a mistyped mapping is rejected by exactly the same
        // rules that reject it at checkout rather than by a second copy of them.
        Assert.Null(Catalogue().ResolveByPriceId("price_test_free_should_never_resolve"));
    }

    [Fact]
    public void Price_ids_are_matched_case_sensitively()
    {
        // A Stripe price id is an opaque provider identifier, not something a human types.
        // Matching "PRICE_ABC" to "price_abc" would invent an equivalence Stripe never
        // promised — unlike the plan key, which does arrive from a request body.
        Assert.Null(Catalogue().ResolveByPriceId(StripePayloads.ProMonthlyPriceId.ToUpperInvariant()));
    }

    [Fact]
    public void Surrounding_whitespace_in_configuration_is_tolerated()
    {
        var catalogue = new PlanCatalogue { Prices = { ["pro-monthly"] = $"  {StripePayloads.ProMonthlyPriceId}  " } };

        Assert.NotNull(catalogue.ResolveByPriceId(StripePayloads.ProMonthlyPriceId));
    }
}
