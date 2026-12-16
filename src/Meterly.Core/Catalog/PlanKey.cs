namespace Meterly.Core.Catalog;

/// <summary>
/// The stable identity of a plan tier.
/// </summary>
/// <remarks>
/// WHY a string-backed key rather than an int enum persisted as its numeric value:
/// this value appears in URLs ("/checkout?plan=pro"), in Stripe price lookup keys, in
/// webhook metadata and in support conversations. An int is meaningless in all of those
/// places, and renumbering an enum silently remaps historical rows.
///
/// WHY it is a closed set rather than a free string: Phase 2's entire security argument
/// is that the client sends a *plan key* and the server resolves the price. A plan key
/// that can be any string is an open door — the server must be able to reject
/// "pro-but-cheaper" at parse time, not at payment time.
/// </remarks>
public enum PlanKey
{
    /// <summary>1,000 calls/month, no card required, no Stripe subscription at all.</summary>
    Free = 1,

    /// <summary>$29/month or $290/year, 50,000 calls, 14-day trial.</summary>
    Pro = 2,

    /// <summary>$99/month or $990/year, 500,000 calls.</summary>
    Scale = 3,
}
