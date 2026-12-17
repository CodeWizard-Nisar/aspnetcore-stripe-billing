using Meterly.Billing.Catalog;
using Meterly.Core.Catalog;

namespace Meterly.Tests.Billing;

/// <summary>
/// The server-side price lookup. These tests are the security boundary for Phase 2:
/// everything here is about what a caller CANNOT make the server charge.
/// </summary>
public class PlanCatalogueTests
{
    private static PlanCatalogue FullyConfigured() => new()
    {
        Prices =
        {
            ["pro-monthly"] = "price_pro_monthly_test",
            ["pro-yearly"] = "price_pro_yearly_test",
            ["scale-monthly"] = "price_scale_monthly_test",
            ["scale-yearly"] = "price_scale_yearly_test",
        },
    };

    [Fact]
    public void A_known_plan_resolves_to_the_configured_price()
    {
        var result = FullyConfigured().Resolve("pro-monthly");

        Assert.True(result.IsSuccess);
        Assert.Equal("price_pro_monthly_test", result.Plan.PriceId);
        Assert.Equal(PlanKey.Pro, result.Plan.Key);
        Assert.Equal(BillingInterval.Monthly, result.Plan.Interval);

        // The resolved plan also carries what the customer GETS, read from the domain
        // catalogue — so the endpoint never has to look up quota or trial length itself.
        Assert.Equal(50_000, result.Plan.Definition.IncludedCalls);
        Assert.Equal(14, result.Plan.Definition.TrialDays);
    }

    [Theory]
    [InlineData("Pro-Monthly")]
    [InlineData("PRO-MONTHLY")]
    [InlineData("  pro-monthly  ")]
    public void Resolution_is_case_insensitive_and_trims(string planKey)
    {
        // The value arrives from an HTTP body and from hand-edited config. "Pro-Monthly"
        // and "pro-monthly" must not be two different things.
        Assert.True(FullyConfigured().Resolve(planKey).IsSuccess);
    }

    // ===== What a caller cannot do =====

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nonsense")]
    [InlineData("enterprise-monthly")]   // a tier we do not sell
    [InlineData("pro-weekly")]           // an interval we do not sell
    [InlineData("pro")]                  // no interval
    [InlineData("pro-monthly-cheap")]    // near-miss probing
    [InlineData("price_1Qx123")]         // sending a Stripe price id directly
    public void An_unknown_key_resolves_to_nothing_and_is_a_client_error(string? planKey)
    {
        var result = FullyConfigured().Resolve(planKey);

        Assert.False(result.IsSuccess);
        Assert.Equal(PlanResolution.UnknownPlanKey, result.Outcome);
        Assert.True(result.IsClientError, "an unrecognised key is the caller's mistake: 400");
    }

    [Fact]
    public void Sending_a_price_id_does_not_work_even_if_it_is_a_real_one()
    {
        // THE ATTACK THE INDIRECTION EXISTS TO STOP. The caller names the thing to be
        // charged for, so the caller chooses what they pay. Here they post a genuine,
        // configured price id — and it still does not resolve, because the lookup goes
        // key -> price, never price -> price.
        var result = FullyConfigured().Resolve("price_pro_monthly_test");

        Assert.False(result.IsSuccess);
        Assert.Equal(PlanResolution.UnknownPlanKey, result.Outcome);
    }

    [Theory]
    [InlineData("2-1")]
    [InlineData("2-Monthly")]
    [InlineData("Pro-1")]
    public void Numeric_enum_values_are_rejected(string planKey)
    {
        // Enum.TryParse happily turns "2" into PlanKey.Pro. Left alone that gives a caller
        // a second spelling for every key — one that bypasses whatever the configured keys
        // actually say, and that no reviewer reading appsettings would recognise.
        var result = FullyConfigured().Resolve(planKey);

        Assert.False(result.IsSuccess);
        Assert.Equal(PlanResolution.UnknownPlanKey, result.Outcome);
    }

    [Fact]
    public void Free_is_a_real_plan_but_cannot_be_checked_out()
    {
        // Free has no card and deliberately no Stripe subscription behind it, so there is
        // nothing to check out. Distinct from "unknown" because it deserves a different
        // message: "sign up" rather than "no such plan".
        var result = FullyConfigured().Resolve("free-none");

        Assert.False(result.IsSuccess);
        Assert.Equal(PlanResolution.NotPurchasable, result.Outcome);
        Assert.True(result.IsClientError);
    }

    // ===== Our mistakes, told apart from theirs =====

    [Fact]
    public void A_plan_with_no_configured_price_is_a_server_error_not_a_client_one()
    {
        // The plan is real and sellable; this environment just has no price id for it.
        // Returning 400 here would send an operator hunting through client code for a bug
        // that is in appsettings. 503 points at the right place.
        var catalogue = new PlanCatalogue { Prices = { ["pro-monthly"] = "price_x" } };

        var result = catalogue.Resolve("scale-monthly");

        Assert.False(result.IsSuccess);
        Assert.Equal(PlanResolution.PriceNotConfigured, result.Outcome);
        Assert.False(result.IsClientError, "an unconfigured price is OUR fault: 503, not 400");
    }

    [Fact]
    public void An_empty_price_id_counts_as_unconfigured()
    {
        // appsettings.json ships with "" placeholders so the app runs before you have a
        // Stripe account. An empty string must not read as configured, or checkout sends
        // Stripe a blank price and fails with something far less clear.
        var catalogue = new PlanCatalogue { Prices = { ["pro-monthly"] = "  " } };

        Assert.Equal(PlanResolution.PriceNotConfigured, catalogue.Resolve("pro-monthly").Outcome);
    }

    [Fact]
    public void Startup_diagnostics_name_the_missing_plans()
    {
        var catalogue = new PlanCatalogue { Prices = { ["pro-monthly"] = "price_x" } };

        var missing = catalogue.FindUnconfiguredPlans();

        Assert.Equal(3, missing.Count);
        Assert.Contains("pro-yearly", missing);
        Assert.Contains("scale-monthly", missing);
        Assert.Contains("scale-yearly", missing);

        // Free is not listed: it is not sold for money, so it needs no price id.
        Assert.DoesNotContain("free-none", missing);
    }

    [Fact]
    public void Startup_diagnostics_name_configured_keys_that_match_no_plan()
    {
        // A typo in appsettings that would otherwise sit there silently, taking a real
        // payment for a plan with no Plan row to attach a subscription to.
        var catalogue = new PlanCatalogue
        {
            Prices =
            {
                ["pro-monthly"] = "price_x",
                ["pro-montly"] = "price_typo",
                ["enterprise-yearly"] = "price_invented",
            },
        };

        var unrecognised = catalogue.FindUnrecognisedKeys();

        Assert.Contains("pro-montly", unrecognised);
        Assert.Contains("enterprise-yearly", unrecognised);
        Assert.DoesNotContain("pro-monthly", unrecognised);
    }

    [Fact]
    public void A_fully_configured_catalogue_reports_no_problems()
    {
        var catalogue = FullyConfigured();

        Assert.Empty(catalogue.FindUnconfiguredPlans());
        Assert.Empty(catalogue.FindUnrecognisedKeys());
    }

    [Fact]
    public void Every_paid_plan_in_the_domain_catalogue_has_a_canonical_key()
    {
        // Guards the two halves against drifting apart: add a tier to Core's PlanCatalog
        // and this fails until the key is configurable here too.
        foreach (var definition in PlanCatalog.Definitions.Where(d => d.RequiresPaymentMethod))
        {
            var key = PlanCatalogue.BuildKey(definition.Key, definition.Interval);

            var catalogue = new PlanCatalogue { Prices = { [key] = "price_test" } };

            Assert.True(
                catalogue.Resolve(key).IsSuccess,
                $"'{key}' is sold by the domain catalogue but does not resolve here.");
        }
    }
}
