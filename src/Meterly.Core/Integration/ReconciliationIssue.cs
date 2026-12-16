using Meterly.Core.Common;

namespace Meterly.Core.Integration;

/// <summary>
/// A recorded disagreement between Meterly's replica and the provider's truth.
/// </summary>
/// <remarks>
/// WHY THIS TABLE EXISTS AT ALL, which is the real lesson:
///
/// The nightly job compares every local subscription against Stripe. It finds one that
/// says `active` locally and `canceled` at Stripe. The obvious move is to fix it — set
/// the local row to canceled and move on. Self-healing. Nobody paged.
///
/// Do not do that. Three reasons, in increasing order of how badly they end.
///
/// 1. YOU HAVE DESTROYED THE EVIDENCE. The mismatch existed because something is broken:
///    a webhook handler with a bug, an endpoint that was down, a race in your own code.
///    Silent correction fixes the symptom and erases the only signal that the cause
///    exists. The bug stays, and keeps producing mismatches, and keeps getting quietly
///    corrected, until one day it produces a mismatch the job cannot correct.
///
/// 2. YOU DO NOT ACTUALLY KNOW WHICH SIDE IS WRONG. "Stripe is the source of truth" is
///    true for subscription status and false for things like usage you have recorded but
///    not yet reported. Worse, the local row might be *newer*: a webhook you are about
///    to process in thirty seconds may be the correct state, and the job has just
///    overwritten it with data read moments earlier. Now the real event arrives, is
///    applied, and the row flips back — flapping, with each flip firing whatever side
///    effects you attached to the transition.
///
/// 3. CORRECTIONS HAVE SIDE EFFECTS, AND NOBODY APPROVED THEM. Flipping a subscription
///    to canceled revokes access. Flipping an invoice to paid may dispatch a receipt.
///    Adjusting a credit balance changes what a customer may spend. A nightly job doing
///    that unattended, in bulk, with no record, is how you wake up to two hundred
///    customers locked out because the job ran during a Stripe API incident and read
///    nulls. A dry-run that writes rows cannot cause that outage. A self-healing job can.
///
/// So the job's output is a row here: what we think, what they think, when we noticed.
/// A human decides. Phase 5 builds the comparison; the rule it obeys is this one.
/// </remarks>
public class ReconciliationIssue : Entity
{
    private ReconciliationIssue()
    {
        EntityType = string.Empty;
        Description = string.Empty;
    }

    public ReconciliationIssue(
        ReconciliationIssueType issueType,
        ReconciliationSeverity severity,
        string entityType,
        Guid? localEntityId,
        string? providerObjectId,
        string description,
        string? localValue,
        string? providerValue,
        DateTimeOffset detectedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);

        IssueType = issueType;
        Severity = severity;
        EntityType = entityType;
        LocalEntityId = localEntityId;
        ProviderObjectId = providerObjectId;
        Description = description;
        LocalValue = localValue;
        ProviderValue = providerValue;
        DetectedAt = detectedAt;
        LastSeenAt = detectedAt;
        OccurrenceCount = 1;
    }

    public ReconciliationIssueType IssueType { get; private set; }

    public ReconciliationSeverity Severity { get; private set; }

    /// <summary>e.g. "Subscription", "Invoice". A string, not a Type — this is data for humans.</summary>
    public string EntityType { get; private set; }

    /// <summary>Null when the whole point is that no local row exists.</summary>
    public Guid? LocalEntityId { get; private set; }

    /// <summary>Null when the whole point is that no provider object exists.</summary>
    public string? ProviderObjectId { get; private set; }

    public string Description { get; private set; }

    /// <summary>
    /// What we believe, and what they believe, as rendered strings.
    /// </summary>
    /// <remarks>
    /// WHY strings rather than typed columns: the same table holds status mismatches
    /// ("active" vs "canceled"), amount mismatches ("2900" vs "9900") and period
    /// mismatches (two timestamps). Typed columns would mean nine nullable column pairs,
    /// eight of which are null on any given row. These values are read by a person on an
    /// admin screen, not computed on — they are a diff, and a diff is text.
    /// </remarks>
    public string? LocalValue { get; private set; }

    public string? ProviderValue { get; private set; }

    public DateTimeOffset DetectedAt { get; private set; }

    /// <summary>
    /// Updated each night the issue is still present.
    /// </summary>
    /// <remarks>
    /// WHY we re-stamp an existing row instead of inserting a new one each night: an
    /// unresolved mismatch would otherwise produce 30 identical rows in a month, and the
    /// admin list becomes unreadable at exactly the moment it matters. The occurrence
    /// count also distinguishes a transient blip (seen once, gone) from genuine rot
    /// (seen 30 nights running) — and those warrant very different responses.
    /// </remarks>
    public DateTimeOffset LastSeenAt { get; private set; }

    public int OccurrenceCount { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    /// <summary>Who resolved it and what they did. Free text, deliberately.</summary>
    public string? ResolutionNote { get; private set; }

    public bool IsResolved => ResolvedAt is not null;

    /// <summary>
    /// A stable key identifying "the same problem", used to find an existing open row
    /// rather than inserting a duplicate.
    /// </summary>
    /// <remarks>
    /// Deliberately excludes the values, so a status mismatch that *changes* from
    /// active/canceled to active/past_due updates the same issue rather than opening a
    /// second one — it is still the same subscription failing to stay in step.
    /// </remarks>
    public string Fingerprint => $"{IssueType}:{EntityType}:{LocalEntityId}:{ProviderObjectId}";

    public void Observe(DateTimeOffset seenAt, string? localValue, string? providerValue)
    {
        LastSeenAt = seenAt;
        OccurrenceCount++;
        LocalValue = localValue;
        ProviderValue = providerValue;
    }

    public void Resolve(DateTimeOffset resolvedAt, string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);

        ResolvedAt = resolvedAt;
        ResolutionNote = note;
    }
}
