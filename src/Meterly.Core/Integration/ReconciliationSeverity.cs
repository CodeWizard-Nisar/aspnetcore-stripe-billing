namespace Meterly.Core.Integration;

/// <summary>How urgently a reconciliation issue needs a human.</summary>
/// <remarks>
/// Severity is assigned by whether the divergence COSTS SOMEBODY MONEY, not by how
/// unusual it looks. A missing display name is cosmetic however odd it is; a customer
/// with product access and no paid subscription is revenue walking out of the door, and a
/// customer billed for a plan they are not on is a refund plus an apology.
/// </remarks>
public enum ReconciliationSeverity
{
    /// <summary>Worth knowing. No money at stake.</summary>
    Info = 0,

    /// <summary>Should be fixed. Money is probably not affected yet.</summary>
    Warning = 1,

    /// <summary>Money is wrong right now, or access is wrong right now.</summary>
    Critical = 2,
}
