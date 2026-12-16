using Meterly.Core.Catalog;
using Meterly.Core.Common;

namespace Meterly.Tests.Domain;

/// <summary>
/// Pins the price list against the brief, so a careless edit to PlanCatalog is caught.
/// </summary>
public class PlanCatalogTests
{
    [Fact]
    public void Free_is_a_thousand_calls_with_no_card_and_no_overage()
    {
        var free = PlanCatalog.Require(PlanKey.Free, BillingInterval.None);

        Assert.Equal(1_000, free.IncludedCalls);
        Assert.False(free.RequiresPaymentMethod);
        Assert.Equal(0, free.TrialDays);

        // Zero, not the standard rate: a free plan with overage billing would try to
        // charge a card that does not exist.
        Assert.Equal(0, free.OveragePerCallMicros);
    }

    [Fact]
    public void Pro_is_29_a_month_or_290_a_year_with_a_fortnight_trial()
    {
        var monthly = PlanCatalog.Require(PlanKey.Pro, BillingInterval.Monthly);
        var yearly = PlanCatalog.Require(PlanKey.Pro, BillingInterval.Yearly);

        Assert.Equal(Money.Usd(2_900), monthly.Price);
        Assert.Equal(Money.Usd(29_000), yearly.Price);
        Assert.Equal(50_000, monthly.IncludedCalls);
        Assert.Equal(50_000, yearly.IncludedCalls);
        Assert.Equal(14, monthly.TrialDays);
        Assert.Equal(14, yearly.TrialDays);
    }

    [Fact]
    public void Scale_is_99_a_month_or_990_a_year_with_no_trial()
    {
        var monthly = PlanCatalog.Require(PlanKey.Scale, BillingInterval.Monthly);
        var yearly = PlanCatalog.Require(PlanKey.Scale, BillingInterval.Yearly);

        Assert.Equal(Money.Usd(9_900), monthly.Price);
        Assert.Equal(Money.Usd(99_000), yearly.Price);
        Assert.Equal(500_000, monthly.IncludedCalls);

        // Deliberate: a 14-day trial of a $99 plan with half a million calls is an
        // attractive thing to abuse.
        Assert.Equal(0, monthly.TrialDays);
        Assert.Equal(0, yearly.TrialDays);
    }

    [Fact]
    public void Annual_plans_are_priced_at_ten_months()
    {
        // "Two months free" has to actually be true on the pricing page.
        var proMonthly = PlanCatalog.Require(PlanKey.Pro, BillingInterval.Monthly);
        var proYearly = PlanCatalog.Require(PlanKey.Pro, BillingInterval.Yearly);

        Assert.Equal(proMonthly.Price.AmountMinor * 10, proYearly.Price.AmountMinor);
    }

    [Fact]
    public void Credit_pack_is_100k_calls_for_49_dollars()
    {
        Assert.Equal(100_000, PlanCatalog.CreditPackCalls);
        Assert.Equal(Money.Usd(4_900), PlanCatalog.CreditPackPrice);
    }

    [Fact]
    public void Every_key_and_interval_pair_appears_at_most_once()
    {
        // A duplicate would seed two Plan rows for one tier and split subscriptions
        // between them. The unique index in PlanConfiguration enforces it at the
        // database; this catches it before a migration is even run.
        var pairs = PlanCatalog.Definitions.Select(d => (d.Key, d.Interval)).ToList();

        Assert.Equal(pairs.Count, pairs.Distinct().Count());
    }

    [Fact]
    public void Requesting_a_plan_that_does_not_exist_throws_rather_than_returning_null()
    {
        // Free is only sold with interval None. A null here would flow into checkout and
        // fail somewhere far less informative.
        Assert.Throws<KeyNotFoundException>(
            () => PlanCatalog.Require(PlanKey.Free, BillingInterval.Monthly));
    }

    [Fact]
    public void Every_paid_plan_requires_a_payment_method()
    {
        Assert.All(
            PlanCatalog.Definitions.Where(d => d.Price.AmountMinor > 0),
            d => Assert.True(d.RequiresPaymentMethod));
    }
}
