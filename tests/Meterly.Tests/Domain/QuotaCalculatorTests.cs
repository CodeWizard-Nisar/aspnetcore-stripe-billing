using Meterly.Core.Catalog;
using Meterly.Core.Common;
using Meterly.Core.Usage;

namespace Meterly.Tests.Domain;

/// <summary>
/// The spec for TODO(nisar) in <see cref="QuotaCalculator"/>. Remove the Skips as you go.
/// </summary>
public class QuotaCalculatorTests
{
    private static readonly BillingPeriod Period = new(
        new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero));

    private static Plan ProMonthly() => PlanCatalog.Require(PlanKey.Pro, BillingInterval.Monthly).ToPlan();

    private static Plan FreePlan() => PlanCatalog.Require(PlanKey.Free, BillingInterval.None).ToPlan();

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate.")]
    public void Under_quota_means_no_overage()
    {
        var snapshot = QuotaCalculator.Calculate(ProMonthly(), Period, usedCalls: 20_000, creditCalls: 0);

        Assert.Equal(0, snapshot.OverageCalls);
        Assert.Equal(30_000, snapshot.RemainingBeforeOverage);
        Assert.True(snapshot.OverageCharge.IsZero);
    }

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate.")]
    public void Exactly_at_quota_is_not_overage()
    {
        // Off-by-one at the quota boundary charges a customer for a call they were
        // entitled to. The included allowance is inclusive: 50,000 calls on a
        // 50,000-call plan costs nothing extra.
        var snapshot = QuotaCalculator.Calculate(ProMonthly(), Period, usedCalls: 50_000, creditCalls: 0);

        Assert.Equal(0, snapshot.OverageCalls);
        Assert.True(snapshot.OverageCharge.IsZero);
    }

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate.")]
    public void Overage_is_priced_once_on_the_summed_total()
    {
        // 60,000 calls on a 50,000-call plan: 10,000 over, at $0.001 each, is $10.00.
        //
        // THE trap: 10,000 individual calls each priced at 1,000 micros and rounded to
        // minor units individually is 10,000 x $0.00 = $0.00. Round once, on the total.
        var snapshot = QuotaCalculator.Calculate(ProMonthly(), Period, usedCalls: 60_000, creditCalls: 0);

        Assert.Equal(10_000, snapshot.OverageCalls);
        Assert.Equal(Money.Usd(1_000), snapshot.OverageCharge);
    }

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate.")]
    public void A_part_cent_overage_total_rounds_the_way_you_documented()
    {
        // 50,005 calls: 5 over, at 1,000 micros each = 5,000 micros = half a cent.
        // There is no universally right answer. Pick one, state it in the comment on
        // Calculate, and assert it here. (Rounding in the merchant's favour on every
        // invoice is a decision a finance team will eventually ask you about, so be able
        // to explain it.)
        var snapshot = QuotaCalculator.Calculate(ProMonthly(), Period, usedCalls: 50_005, creditCalls: 0);

        Assert.Equal(5, snapshot.OverageCalls);
        Assert.Fail("Assert your chosen rounding for a half-cent total.");
    }

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate — the ordering decision.")]
    public void Credits_are_not_wasted_when_the_plan_allowance_would_cover_the_usage()
    {
        // THE design question from the TODO hint.
        //
        // Pro includes 50,000. The customer used 60,000 and holds a 100,000-call pack.
        // Either ordering produces a $0 bill this month, so the bill does not
        // distinguish them. What distinguishes them is the pack's remaining balance:
        // consume the plan allowance first and 90,000 credits survive into next month;
        // consume credits first and only 40,000 do, with 50,000 of paid-for plan
        // allowance thrown away.
        //
        // Assert the balance you believe is correct. The number you write here is the
        // answer to "did I understand what the customer paid for?".
        var snapshot = QuotaCalculator.Calculate(ProMonthly(), Period, usedCalls: 60_000, creditCalls: 100_000);

        Assert.Equal(0, snapshot.OverageCalls);
        Assert.Fail("Assert the credit consumption ordering you chose, and say why.");
    }

    [Fact(Skip = "TODO(nisar): implement QuotaCalculator.Calculate.")]
    public void Free_plan_never_bills_overage()
    {
        // Free has OveragePricePerCallMicros == 0 because there is no card to charge.
        // Going over must produce a charge of zero — the enforcement is a hard cap in the
        // API layer, not a bill.
        var snapshot = QuotaCalculator.Calculate(FreePlan(), Period, usedCalls: 5_000, creditCalls: 0);

        Assert.True(snapshot.OverageCharge.IsZero);
    }

    [Fact]
    public void Micros_conversion_factor_is_documented_and_correct()
    {
        // This one passes already. It pins the constant that everything else depends on:
        // 1 major unit = 100 minor = 1,000,000 micros, therefore 1 minor = 10,000 micros.
        // Getting it wrong by 10x is easy and invisible until an invoice is ten times too
        // large.
        Assert.Equal(10_000, QuotaCalculator.MicrosPerMinorUnit);
        Assert.Equal(1_000, PlanCatalog.OveragePerCallMicros);

        // $0.001 per call, stated as a sanity check in both directions.
        Assert.Equal(0.001m, PlanCatalog.OveragePerCallMicros / 1_000_000m);
    }
}
