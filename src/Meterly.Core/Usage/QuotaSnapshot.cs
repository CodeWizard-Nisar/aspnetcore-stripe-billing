using Meterly.Core.Catalog;
using Meterly.Core.Common;

namespace Meterly.Core.Usage;

/// <summary>
/// The answer to "where does this customer stand right now?" — computed, never stored.
/// </summary>
/// <param name="Period">The cycle this snapshot describes.</param>
/// <param name="IncludedCalls">Calls bundled into the plan fee.</param>
/// <param name="CreditCalls">Calls available from unexpired credit packs.</param>
/// <param name="UsedCalls">Calls consumed in <paramref name="Period"/>.</param>
/// <param name="OverageCalls">Calls that will be billed as overage.</param>
/// <param name="OverageCharge">What that overage will cost at period end.</param>
public readonly record struct QuotaSnapshot(
    BillingPeriod Period,
    long IncludedCalls,
    long CreditCalls,
    long UsedCalls,
    long OverageCalls,
    Money OverageCharge)
{
    /// <summary>Calls left before overage starts. Floored at zero.</summary>
    public long RemainingBeforeOverage => Math.Max(0, IncludedCalls + CreditCalls - UsedCalls);

    public bool IsInOverage => OverageCalls > 0;

    /// <summary>
    /// Fraction of the included+credit allowance consumed, for the account page's
    /// progress bar. Can exceed 1.0 when in overage — the UI should show that rather
    /// than clamp it, because "you are at 340% of your plan" is the useful message.
    /// </summary>
    public double UtilisationRatio
    {
        get
        {
            var allowance = IncludedCalls + CreditCalls;
            return allowance <= 0 ? 0d : (double)UsedCalls / allowance;
        }
    }
}

/// <summary>
/// Pure quota arithmetic. No database, no Stripe, no clock of its own.
/// </summary>
/// <remarks>
/// WHY this is a static pure function rather than a method on Customer: computing it
/// needs the plan, the usage total for the period and the live credit balance — three
/// things that come from three different queries. Putting it on the entity invites lazy
/// loading inside a hot path, which is how a quota check turns into eleven round-trips.
/// Taking the inputs as parameters makes the data requirements visible at the call site
/// and makes the rules trivially unit-testable, which matters because these rules decide
/// what customers get charged.
/// </remarks>
public static class QuotaCalculator
{
    // TODO(nisar): implement Calculate.
    //
    //   public static QuotaSnapshot Calculate(
    //       Plan plan, BillingPeriod period, long usedCalls, long creditCalls)
    //
    // Hint: the arithmetic is nearly trivial — the ORDER OF CONSUMPTION is the design
    // decision, and it decides how much money the customer is charged.
    //
    // Given Pro (50,000 included, $0.001 overage), 60,000 calls used, and a credit pack
    // with 100,000 calls on it, there are two defensible answers:
    //
    //   (a) Plan allowance first, then credits: 50,000 included absorbs the first
    //       50,000; the remaining 10,000 come off the pack; overage is 0 and the pack
    //       has 90,000 left.
    //   (b) Credits first, then plan allowance: the pack absorbs 60,000 and the
    //       included 50,000 go unused this period; overage is 0 and the pack has
    //       40,000 left.
    //
    // Both give a zero bill this month, so the test that distinguishes them is what
    // happens NEXT month: the included allowance resets and the credits do not. Work out
    // which ordering is correct for the customer, i.e. which one does not quietly
    // destroy something they paid for, then implement it.
    //
    // Then the rounding: OverageCharge must be computed ONCE on the summed overage
    // count, as (overageCalls * plan.OveragePricePerCallMicros) converted from micros to
    // minor units. 1,000 micros is $0.001, and one minor unit (1 cent) is 10,000 micros.
    // Do not round per call — 60,000 calls each rounding to zero cents is a bill of $0.00
    // when the right answer is $10.00. Decide and document whether a part-cent total
    // rounds up, down or to nearest, and say why.
    //
    // (QuotaCalculatorTests is the spec; its facts are Skip-ed until this compiles.)
    public static QuotaSnapshot Calculate(
        Plan plan,
        BillingPeriod period,
        long usedCalls,
        long creditCalls)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

    /// <summary>
    /// Converts a micros amount to chargeable minor units.
    /// </summary>
    /// <remarks>
    /// Provided because the conversion factor is the kind of thing that is easy to get
    /// wrong by a factor of ten and hard to notice: 1 major unit = 100 minor units =
    /// 1,000,000 micros, therefore 1 minor unit = 10,000 micros.
    /// </remarks>
    public const long MicrosPerMinorUnit = 10_000;
}
