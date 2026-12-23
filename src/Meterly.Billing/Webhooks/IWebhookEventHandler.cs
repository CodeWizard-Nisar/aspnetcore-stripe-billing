using Meterly.Core.Integration;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// What a handler decided to do with an event.
/// </summary>
/// <remarks>
/// Two successful outcomes, not one, because "we applied it" and "we correctly chose not to
/// apply it" are different facts and the difference is the first thing anyone asks during a
/// billing incident. A handler that skipped an event because the ordering guard found it
/// stale did its job perfectly; collapsing that into the same status as a handler that
/// updated a subscription loses the only evidence of why a customer's record did not change.
///
/// Note that FAILURE is not one of the options. A handler reports what it did; it throws when
/// it could not. That is deliberate — see <see cref="IWebhookEventHandler"/>.
/// </remarks>
public sealed record WebhookHandlerResult
{
    private WebhookHandlerResult(bool wasApplied, string? relatedObjectId, string? reason)
    {
        WasApplied = wasApplied;
        RelatedObjectId = relatedObjectId;
        Reason = reason;
    }

    public bool WasApplied { get; }

    /// <summary>
    /// The Stripe id of the thing this event was about, e.g. "sub_1Qx..." .
    /// </summary>
    /// <remarks>
    /// Recorded on the inbox row so the admin timeline can show a subscription's events
    /// without re-parsing every stored payload to find out which rows mention it. Cheap to
    /// capture here, expensive to reconstruct later.
    /// </remarks>
    public string? RelatedObjectId { get; }

    /// <summary>Why the event was skipped. Null when it was applied.</summary>
    public string? Reason { get; }

    public static WebhookHandlerResult Applied(string? relatedObjectId = null) =>
        new(wasApplied: true, relatedObjectId, reason: null);

    public static WebhookHandlerResult Skipped(string reason, string? relatedObjectId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new WebhookHandlerResult(wasApplied: false, relatedObjectId, reason);
    }
}

/// <summary>
/// Applies one type of Stripe event to Meterly's own state.
/// </summary>
/// <remarks>
/// ONE HANDLER PER EVENT TYPE, enforced by <see cref="WebhookEventHandlerRegistry"/>, which
/// throws at startup if two claim the same type. That restriction is not tidiness.
///
/// Suppose two handlers ran for `invoice.paid`: one marks the invoice paid, the other emails
/// a receipt. The first succeeds, the second throws. The row is marked failed and retried —
/// and the retry runs BOTH again, so the invoice is marked paid a second time and, if that
/// part is not itself idempotent, you have double-counted. With one handler per type the unit
/// of retry and the unit of work are the same thing, which is the only arrangement where "try
/// again" has a simple meaning. Two effects that must both happen belong in one handler, in
/// one transaction, where either both land or neither does.
///
/// HANDLERS SIGNAL FAILURE BY THROWING, and are given no way to return it. A returned failure
/// is easy to forget to check, and the cost of forgetting is an event marked Processed that
/// was never applied — a silent, permanent divergence from Stripe that no retry will ever
/// correct, because the row is terminal. An exception cannot be ignored by accident. The
/// processor catches it, records the message, and schedules the retry.
///
/// A HANDLER MUST ASSUME IT MAY RUN TWICE on the same event. The unique index guarantees the
/// event is STORED once; it guarantees nothing about how many times it is APPLIED, because a
/// worker can die after the handler's work commits and before the row is marked Processed.
/// The inbox turns at-least-once delivery into at-least-once processing — not into
/// exactly-once. Idempotency inside the handler is what closes the gap, and there is no
/// mechanism that will close it for you.
/// </remarks>
public interface IWebhookEventHandler
{
    /// <summary>
    /// The exact Stripe event types this handler owns, e.g. "customer.subscription.updated".
    /// </summary>
    /// <remarks>
    /// A COLLECTION RATHER THAN A SINGLE TYPE, which is a deliberate change from how this
    /// interface shipped one step ago. The invariant that matters is "each event type has
    /// exactly one handler", and the registry still enforces exactly that. The inverse —
    /// "each handler has exactly one event type" — buys nothing and costs real clarity:
    /// `customer.subscription.created`, `.updated` and `.deleted` all carry the same
    /// subscription object and all do the same thing with it, so forcing one class per type
    /// produces three classes whose only difference is a string constant. Three copies of a
    /// reconciliation rule is how the copies drift.
    ///
    /// The line to hold is that a handler owning several types must do the SAME work for all
    /// of them. The moment a handler needs `if (eventType == ...)` to decide what to do, it
    /// is two handlers sharing a file.
    /// </remarks>
    IReadOnlyCollection<string> EventTypes { get; }

    /// <param name="inboxEvent">
    /// The stored row, including the raw payload. Handlers read it; they must not change its
    /// status — recording the outcome is the processor's job, and a handler that marks its
    /// own row has quietly taken over the retry bookkeeping.
    /// </param>
    Task<WebhookHandlerResult> HandleAsync(WebhookEvent inboxEvent, CancellationToken cancellationToken);
}
