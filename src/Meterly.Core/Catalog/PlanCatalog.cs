using Meterly.Core.Common;

namespace Meterly.Core.Catalog;

/// <summary>
/// The canonical Meterly price list, as domain facts.
/// </summary>
/// <remarks>
/// WHY the numbers live in code rather than only in the database: these are the values
/// the pricing page, the quota check and the tests must all agree on, and a seed script
/// that has drifted from the test fixtures is a bug that only shows up in production.
/// Defining them once and seeding the database FROM this is how they stay in step.
///
/// WHY they are nonetheless also persisted as Plan rows (see Infrastructure's seeding):
/// invoices and subscriptions need a foreign key to a plan that still exists years
/// later, after the price list has moved on. The code is the current catalogue; the
/// table is the historical one.
///
/// And once more, because it is the thing people get wrong: THERE ARE NO STRIPE PRICE
/// IDS HERE. Phase 2 maps (key, interval) to a price id in Meterly.Billing from
/// configuration, because price ids differ between every Stripe account — yours, mine,
/// and CI's — and hard-coding them makes the project unrunnable for anyone else.
/// </remarks>
public static class PlanCatalog
{
    /// <summary>$0.001 per call, expressed in micros. Applies to Pro and Scale.</summary>
    public const long OveragePerCallMicros = 1_000;

    /// <summary>Credit pack: $49 buys 100,000 extra calls.</summary>
    public const long CreditPackCalls = 100_000;

    public static readonly Money CreditPackPrice = Money.Usd(4_900);

    /// <summary>
    /// Every sellable (tier, interval) combination.
    /// </summary>
    /// <remarks>
    /// Note that Free appears once with <see cref="BillingInterval.None"/> rather than as
    /// a $0 monthly plan. A $0 subscription is a real Stripe object that generates $0
    /// invoices every month, each one an event your webhook handler must process and
    /// your invoice list must render. Modelling Free as "no subscription at all" avoids
    /// that entire class of noise — and means a Free user costs nothing to carry.
    /// </remarks>
    public static IReadOnlyList<PlanDefinition> Definitions { get; } =
    [
        new(
            Key: PlanKey.Free,
            Interval: BillingInterval.None,
            Name: "Free",
            Description: "1,000 API calls a month. No card required.",
            Price: Money.Usd(0),
            IncludedCalls: 1_000,
            // WHY zero and not OveragePerCallMicros: a free plan with overage billing
            // would charge a card that does not exist. Free users are hard-capped
            // instead — the quota is a wall, not a threshold.
            OveragePerCallMicros: 0,
            TrialDays: 0,
            RequiresPaymentMethod: false,
            DisplayOrder: 10),

        new(
            Key: PlanKey.Pro,
            Interval: BillingInterval.Monthly,
            Name: "Pro",
            Description: "50,000 API calls a month, then $0.001 per call.",
            Price: Money.Usd(2_900),
            IncludedCalls: 50_000,
            OveragePerCallMicros: OveragePerCallMicros,
            TrialDays: 14,
            RequiresPaymentMethod: true,
            DisplayOrder: 20),

        new(
            Key: PlanKey.Pro,
            Interval: BillingInterval.Yearly,
            Name: "Pro (annual)",
            Description: "50,000 API calls a month, billed yearly. Two months free.",
            Price: Money.Usd(29_000),
            IncludedCalls: 50_000,
            OveragePerCallMicros: OveragePerCallMicros,
            TrialDays: 14,
            RequiresPaymentMethod: true,
            DisplayOrder: 21),

        new(
            Key: PlanKey.Scale,
            Interval: BillingInterval.Monthly,
            Name: "Scale",
            Description: "500,000 API calls a month, then $0.001 per call.",
            Price: Money.Usd(9_900),
            IncludedCalls: 500_000,
            OveragePerCallMicros: OveragePerCallMicros,
            // No trial on Scale: a 14-day trial of a $99 plan with a 500,000-call
            // allowance is an attractive thing to abuse.
            TrialDays: 0,
            RequiresPaymentMethod: true,
            DisplayOrder: 30),

        new(
            Key: PlanKey.Scale,
            Interval: BillingInterval.Yearly,
            Name: "Scale (annual)",
            Description: "500,000 API calls a month, billed yearly. Two months free.",
            Price: Money.Usd(99_000),
            IncludedCalls: 500_000,
            OveragePerCallMicros: OveragePerCallMicros,
            TrialDays: 0,
            RequiresPaymentMethod: true,
            DisplayOrder: 31),
    ];

    public static PlanDefinition Require(PlanKey key, BillingInterval interval) =>
        Definitions.FirstOrDefault(d => d.Key == key && d.Interval == interval)
        ?? throw new KeyNotFoundException($"No plan defined for {key}/{interval}.");
}

/// <summary>An immutable catalogue entry. Converted to a <see cref="Plan"/> row at seed time.</summary>
public sealed record PlanDefinition(
    PlanKey Key,
    BillingInterval Interval,
    string Name,
    string Description,
    Money Price,
    long IncludedCalls,
    long OveragePerCallMicros,
    int TrialDays,
    bool RequiresPaymentMethod,
    int DisplayOrder)
{
    public Plan ToPlan() => new(
        Key,
        Interval,
        Name,
        Description,
        Price,
        IncludedCalls,
        OveragePerCallMicros,
        TrialDays,
        RequiresPaymentMethod,
        DisplayOrder);
}
