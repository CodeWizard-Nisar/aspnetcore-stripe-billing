using Meterly.Core.Common;

namespace Meterly.Core.Catalog;

/// <summary>
/// One purchasable tier/interval combination, as Meterly understands it.
/// </summary>
/// <remarks>
/// NOTE WHAT IS ABSENT: there is no StripePriceId on this entity.
///
/// That is a deliberate and slightly unintuitive boundary call, and it is worth
/// understanding because it is the clearest example of the rule in this whole project.
/// Elsewhere (Customer, Subscription) we happily store Stripe ids as strings, because
/// the identity correlation "our customer X is their customer cus_123" is a fact about
/// our data. A *price id*, though, is not correlation — it is the provider's pricing
/// configuration, which belongs to the provider's catalogue. Putting it here would mean
/// Meterly.Core knows how Stripe is configured, and that a price change in the Stripe
/// dashboard requires a database migration.
///
/// So: the facts a human can read off the pricing page live here (what you get, what it
/// costs, how long the trial is). The mapping from (PlanKey, BillingInterval) to a
/// Stripe price id lives in Meterly.Billing, driven by configuration. Phase 2 builds
/// that lookup, and the reason the lookup exists at all is the price-tampering attack:
/// the browser is only ever allowed to say "pro, yearly", never "$2.90".
/// </remarks>
public class Plan : Entity
{
    // EF Core materialises entities through a parameterless constructor; keeping it
    // private means application code is forced through the real one below.
    private Plan()
    {
        Name = string.Empty;
        Description = string.Empty;
        Currency = "USD";
    }

    public Plan(
        PlanKey key,
        BillingInterval interval,
        string name,
        string description,
        Money price,
        long includedCallsPerPeriod,
        long overagePricePerCallMicros,
        int trialDays,
        bool requiresPaymentMethod,
        int displayOrder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(includedCallsPerPeriod);
        ArgumentOutOfRangeException.ThrowIfNegative(overagePricePerCallMicros);
        ArgumentOutOfRangeException.ThrowIfNegative(trialDays);

        Key = key;
        Interval = interval;
        Name = name;
        Description = description;
        PriceMinor = price.AmountMinor;
        Currency = price.Currency;
        IncludedCallsPerPeriod = includedCallsPerPeriod;
        OveragePricePerCallMicros = overagePricePerCallMicros;
        TrialDays = trialDays;
        RequiresPaymentMethod = requiresPaymentMethod;
        DisplayOrder = displayOrder;
        IsActive = true;
    }

    public PlanKey Key { get; private set; }

    public BillingInterval Interval { get; private set; }

    public string Name { get; private set; }

    public string Description { get; private set; }

    /// <summary>Recurring amount in minor units. 2900 == $29.00/month.</summary>
    public long PriceMinor { get; private set; }

    public string Currency { get; private set; }

    public Money Price => new(PriceMinor, Currency);

    /// <summary>Calls included in the subscription fee, per billing period.</summary>
    public long IncludedCallsPerPeriod { get; private set; }

    /// <summary>
    /// Price per call above the included allowance, in MICROS (millionths of a major
    /// currency unit). $0.001/call == 1,000 micros.
    ///
    /// WHY micros rather than reusing Money: $0.001 is a tenth of a cent, which is not
    /// representable in minor units at all. Money.AmountMinor would have to be 0, and
    /// every overage charge would come out free. Google's billing APIs use micros for
    /// exactly this reason. The conversion to a chargeable amount happens once, on the
    /// summed total at period end — never per call — which is also the only rounding
    /// point in the system.
    /// </summary>
    public long OveragePricePerCallMicros { get; private set; }

    /// <summary>Length of the free trial in days; 0 means no trial.</summary>
    public int TrialDays { get; private set; }

    /// <summary>
    /// Whether checkout must collect a card. False for Free — and NOT merely cosmetic:
    /// Phase 2 refuses to create a Checkout Session for a plan that does not require
    /// payment, because the Free tier has no Stripe subscription behind it at all.
    /// </summary>
    public bool RequiresPaymentMethod { get; private set; }

    public int DisplayOrder { get; private set; }

    /// <summary>
    /// Soft-delete flag. WHY plans are never hard-deleted: invoices reference the plan
    /// they were billed under, and an invoice from 2026 must still render correctly in
    /// 2029 after the plan has been withdrawn from sale. Deleting catalogue rows that
    /// historical financial records point at is how you get an admin screen that throws.
    /// </summary>
    public bool IsActive { get; private set; }

    public void Deactivate() => IsActive = false;
}
