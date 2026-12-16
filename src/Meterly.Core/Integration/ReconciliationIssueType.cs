namespace Meterly.Core.Integration;

/// <summary>
/// The kinds of divergence between Meterly's replica and the provider's truth.
/// </summary>
/// <remarks>
/// WHY these are enumerated rather than left as a free-text description: each kind has a
/// different cause and a different correct remedy, and an operator triaging a list of
/// fifty issues needs to group them. A free-text "subscription mismatch" column means
/// every issue gets read individually, which means they do not get read at all.
/// </remarks>
public enum ReconciliationIssueType
{
    /// <summary>Exists at the provider, no local row. Usually a webhook we never received.</summary>
    MissingLocally = 1,

    /// <summary>Exists locally, not at the provider. Usually a failed create we recorded optimistically.</summary>
    MissingAtProvider = 2,

    /// <summary>Both exist; the status fields disagree.</summary>
    StatusMismatch = 3,

    /// <summary>Both exist; a monetary amount disagrees. The most urgent kind.</summary>
    AmountMismatch = 4,

    /// <summary>Both exist; the plan/price disagrees. The customer may be on the wrong price.</summary>
    PlanMismatch = 5,

    /// <summary>Period boundaries disagree, so usage is being attributed to the wrong cycle.</summary>
    PeriodMismatch = 6,

    /// <summary>Usage we recorded was never accepted by the provider, so it will not be billed.</summary>
    UsageNotReported = 7,

    /// <summary>A refund exists at the provider that our ledger does not reflect.</summary>
    RefundMismatch = 8,

    /// <summary>Two provider customers point at one Meterly account, or vice versa.</summary>
    DuplicateProviderObject = 9,
}
