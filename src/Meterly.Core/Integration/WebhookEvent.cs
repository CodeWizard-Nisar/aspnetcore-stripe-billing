using Meterly.Core.Common;

namespace Meterly.Core.Integration;

/// <summary>
/// The INBOX. One row per webhook delivery the provider has made to us.
/// </summary>
/// <remarks>
/// This table is the reason the rest of the system can be correct, so it is worth stating
/// plainly what it is and is not.
///
/// It is NOT an audit log. An audit log is written as a side effect of doing the work.
/// This is written INSTEAD of doing the work. The HTTP endpoint verifies the signature,
/// inserts a row, and returns 200. Nothing else. Application happens later, out of band.
///
/// WHAT BREAKS IF YOU PROCESS INLINE (the thing worth internalising): Stripe's webhook
/// delivery has a timeout — if your endpoint has not responded, the delivery is
/// considered failed and is queued for retry with backoff for up to three days. Now
/// consider an inline handler that updates a subscription, writes an invoice, grants
/// access and sends an email. On a slow day that is over the timeout. Stripe records a
/// failure and retries — so your handler runs a second time, concurrently with the first
/// one which is still going, both of them doing the non-idempotent parts. You get
/// duplicate emails, duplicate credit grants, and deadlocks between the two transactions.
/// The really vicious part is that the work succeeded both times; only the *response* was
/// late. You cannot fix that with a longer timeout on Stripe's side, because you do not
/// control it. The only fix is to make the response fast and unconditional, which means
/// the response cannot depend on the work. Hence an inbox. Repeated delivery failures
/// also eventually get the endpoint disabled and an email to the account owner, which is
/// how teams discover they have been silently dropping billing events for a week.
///
/// THE UNIQUE CONSTRAINT IS THE IDEMPOTENCY MECHANISM. Not a lock, not a cache, not a
/// "check if exists then insert" (which races). A unique index on StripeEventId means the
/// database itself rejects the second delivery of the same event, atomically, with no
/// cooperation needed from application code. Catching that specific violation and
/// returning 200 is the whole of exactly-once delivery.
/// </remarks>
public class WebhookEvent : Entity
{
    private WebhookEvent()
    {
        StripeEventId = string.Empty;
        EventType = string.Empty;
        Payload = string.Empty;
    }

    public WebhookEvent(
        string stripeEventId,
        string eventType,
        string payload,
        DateTimeOffset eventCreatedAt,
        DateTimeOffset receivedAt,
        string? apiVersion,
        bool isLiveMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stripeEventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(payload);

        StripeEventId = stripeEventId;
        EventType = eventType;
        Payload = payload;
        EventCreatedAt = eventCreatedAt;
        ReceivedAt = receivedAt;
        ApiVersion = apiVersion;
        IsLiveMode = isLiveMode;
        Status = WebhookProcessingStatus.Pending;
    }

    /// <summary>
    /// The provider's event id, e.g. "evt_1QxYz...". UNIQUE — this is the exactly-once key.
    /// </summary>
    public string StripeEventId { get; private set; }

    /// <summary>e.g. "invoice.paid", "customer.subscription.updated".</summary>
    public string EventType { get; private set; }

    /// <summary>
    /// The raw JSON body, stored verbatim.
    /// </summary>
    /// <remarks>
    /// WHY the raw body and not a parsed projection: when a handler has a bug, the fix is
    /// to correct the code and replay the event. You can only replay what you kept, and
    /// you cannot replay through a parser that was itself the thing that was wrong. The
    /// raw body is also what the signature was computed over, so it is the only form that
    /// can be re-verified later.
    ///
    /// WHY verbatim matters down to the byte: Stripe's signature covers the exact
    /// payload bytes. Deserialising to an object and re-serialising produces different
    /// bytes (key order, whitespace, number formatting) and the signature will no longer
    /// verify. Phase 3's endpoint reads the request body as a string before anything
    /// touches it.
    /// </remarks>
    public string Payload { get; private set; }

    /// <summary>
    /// The provider's `created` timestamp for this event.
    /// </summary>
    /// <remarks>
    /// This is the field the out-of-order defence runs on, and it is NOT the same as
    /// <see cref="ReceivedAt"/>. The gap between them is exactly the problem: an event
    /// created at 10:00:01 can be received at 10:05 after a retry, long after an event
    /// created at 10:00:04 was received at 10:00:04. Order by created, not by arrival.
    /// </remarks>
    public DateTimeOffset EventCreatedAt { get; private set; }

    /// <summary>When our endpoint accepted the delivery.</summary>
    public DateTimeOffset ReceivedAt { get; private set; }

    /// <summary>
    /// The Stripe API version the event was rendered under, e.g. "2025-11-17.clover".
    /// </summary>
    /// <remarks>
    /// WHY store it: the payload's shape is determined by this version, and it is the
    /// version configured on the webhook endpoint, which can differ from the version your
    /// SDK compiles against. When a replay of a six-month-old event fails to deserialise,
    /// this column is the answer. It is also the first thing to check when a field you
    /// expect is mysteriously absent.
    /// </remarks>
    public string? ApiVersion { get; private set; }

    /// <summary>
    /// Whether the event came from live mode.
    /// </summary>
    /// <remarks>
    /// Meterly is a test-mode-only reference project, so this should always be false.
    /// It is stored anyway because a true here would mean a live-mode endpoint is
    /// pointed at this deployment — which is an incident, and one you want to be able
    /// to detect with a query rather than discover from a customer.
    /// </remarks>
    public bool IsLiveMode { get; private set; }

    public WebhookProcessingStatus Status { get; private set; }

    /// <summary>When processing finished (successfully or by being skipped).</summary>
    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>
    /// How many times we have TRIED to process this row.
    /// </summary>
    /// <remarks>
    /// WHY this is separate from Stripe's own delivery retry count: these count different
    /// things. Stripe counts "times I tried to hand it to you". This counts "times I tried
    /// to apply it after accepting it". A row with attempt_count = 7 and a 200 already
    /// returned to Stripe is invisible to Stripe — as far as they are concerned, delivery
    /// succeeded. Without this column, a handler that fails forever fails silently
    /// forever. This is the column that makes dead-lettering possible.
    /// </remarks>
    public int AttemptCount { get; private set; }

    /// <summary>The most recent failure, truncated. Shown in the admin webhook log.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// When the current/most recent attempt was claimed. A row stuck in
    /// <see cref="WebhookProcessingStatus.Processing"/> with an old value here is a
    /// worker that died mid-flight, and Phase 3's reaper uses exactly that to reclaim it.
    /// </summary>
    public DateTimeOffset? LastAttemptAt { get; private set; }

    /// <summary>
    /// When the next processing attempt becomes eligible. Null means "now".
    /// Lets the worker back off without blocking a thread.
    /// </summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>
    /// Scratch field recording which entity the event was applied to, so the admin
    /// timeline can show a subscription's events without re-parsing every payload.
    /// </summary>
    public string? RelatedObjectId { get; private set; }

    public bool IsTerminal => Status
        is WebhookProcessingStatus.Processed
        or WebhookProcessingStatus.Skipped
        or WebhookProcessingStatus.DeadLettered;

    /// <summary>
    /// Claims this row for processing and increments the attempt counter.
    /// </summary>
    /// <remarks>
    /// WHY the counter increments on CLAIM rather than on failure: a worker that is
    /// killed mid-processing (pod evicted, machine rebooted) never gets to run its
    /// failure path. If the counter only moved on a caught exception, such a row would
    /// be retried forever with attempt_count stuck at 0 and would never dead-letter.
    /// Counting attempts rather than failures makes the guard robust to the failure mode
    /// where your own process dies — which, in a queue worker, is the common one.
    /// </remarks>
    public void BeginAttempt(DateTimeOffset now)
    {
        Status = WebhookProcessingStatus.Processing;
        AttemptCount++;
        LastAttemptAt = now;
        NextAttemptAt = null;
    }

    public void MarkProcessed(DateTimeOffset now, string? relatedObjectId = null)
    {
        Status = WebhookProcessingStatus.Processed;
        ProcessedAt = now;
        LastError = null;
        NextAttemptAt = null;
        RelatedObjectId = relatedObjectId ?? RelatedObjectId;
    }

    /// <summary>Records a deliberate no-op, with the reason.</summary>
    public void MarkSkipped(DateTimeOffset now, string reason)
    {
        Status = WebhookProcessingStatus.Skipped;
        ProcessedAt = now;
        LastError = Truncate(reason);
        NextAttemptAt = null;
    }

    /// <summary>Records a failure and schedules a retry.</summary>
    public void MarkFailed(string error, DateTimeOffset retryAt)
    {
        Status = WebhookProcessingStatus.Pending;
        LastError = Truncate(error);
        NextAttemptAt = retryAt;
    }

    /// <summary>Gives up. Terminal, and visible in admin so a human can act.</summary>
    public void MarkDeadLettered(DateTimeOffset now, string error)
    {
        Status = WebhookProcessingStatus.DeadLettered;
        ProcessedAt = now;
        LastError = Truncate(error);
        NextAttemptAt = null;
    }

    /// <summary>Puts a dead-lettered row back in the queue after a human fixed the cause.</summary>
    public void Requeue()
    {
        Status = WebhookProcessingStatus.Pending;
        ProcessedAt = null;
        NextAttemptAt = null;
    }

    // Exceptions from a webhook handler can carry an enormous stack trace, and an
    // unbounded nvarchar(max) column full of them makes the admin list query slow for
    // no benefit. The first 2,000 characters contain the useful part.
    private static string Truncate(string value) =>
        value.Length <= 2000 ? value : value[..2000];
}
