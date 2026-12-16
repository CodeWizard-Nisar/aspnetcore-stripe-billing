namespace Meterly.Core.Catalog;

/// <summary>How often a recurring plan renews.</summary>
/// <remarks>
/// WHY this is separate from <see cref="PlanKey"/> rather than having Pro-Monthly and
/// Pro-Yearly as distinct plan keys: the quota, the overage rate and the feature set
/// are properties of the *tier*, while the interval only changes the amount and the
/// renewal cadence. Modelling "Pro" once means a monthly-to-yearly switch is an interval
/// change on the same tier, not a tier migration, and the quota logic does not have to
/// know that PlanKey.ProYearly and PlanKey.ProMonthly are secretly the same product.
/// </remarks>
public enum BillingInterval
{
    /// <summary>Not billed on a cycle — the Free tier, and one-off credit packs.</summary>
    None = 0,

    Monthly = 1,

    Yearly = 2,
}
