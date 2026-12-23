using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meterly.Billing.Webhooks;

/// <summary>What happened to one inbox row during one pass.</summary>
public enum WebhookProcessingOutcome
{
    /// <summary>Applied by a handler.</summary>
    Processed = 1,

    /// <summary>Deliberately not applied: no handler, live mode, or the handler declined.</summary>
    Skipped = 2,

    /// <summary>The handler threw. Back to Pending with a retry time.</summary>
    Retrying = 3,

    /// <summary>Out of attempts. Terminal until a human requeues it.</summary>
    DeadLettered = 4,

    /// <summary>Another worker claimed it first. Not an error.</summary>
    LostRace = 5,

    /// <summary>The row disappeared between being listed and being claimed.</summary>
    Vanished = 6,

    /// <summary>The process is shutting down. Returned to Pending, due immediately.</summary>
    Abandoned = 7,
}

/// <summary>A tally of one drain pass, for the worker's log.</summary>
public sealed record WebhookDrainSummary(
    int Considered,
    int Processed,
    int Skipped,
    int Retrying,
    int DeadLettered,
    int LostRace,
    int Abandoned)
{
    public static WebhookDrainSummary Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);

    public bool DidWork => Considered > 0;
}

/// <summary>
/// Drains the webhook inbox: claims due rows, applies them, and records what happened.
/// </summary>
/// <remarks>
/// This is the other half of the inbox pattern. The HTTP endpoint's job is to not lose the
/// event; this is where the event actually means something. The two are deliberately
/// decoupled by a table, which is what lets the endpoint answer in milliseconds while the work
/// takes as long as it takes.
///
/// THE ORDER OF OPERATIONS, and why each step is where it is:
///
///   1. LIST the ids of due rows — read-only, no tracking, cheap.
///   2. For each id, in its OWN scope and its own transaction:
///      a. CLAIM it with a status-guarded UPDATE. Atomic; losing is normal.
///      b. LOAD the claimed row.
///      c. RUN the handler.
///      d. RECORD the outcome.
///
/// WHY A SCOPE PER EVENT rather than one scope for the batch: a DbContext is a unit of work,
/// and these are twenty separate units of work that happen to be convenient to fetch together.
/// Sharing one context means a failure on event three leaves the change tracker holding
/// partial state for events one and two, and the next SaveChanges writes a mixture nobody
/// designed. It also means one poisonous row can fail the batch. Per-event scopes cost more
/// round trips and buy isolation, which is the right trade when the rows are money.
///
/// WHY CLAIM-THEN-LOAD rather than load-then-claim: the claim must be the first write, and it
/// must be conditional on the row still being Pending. Load first and you have read a row that
/// another worker may claim a microsecond later, so your subsequent write is based on a
/// decision that was already stale when you made it.
/// </remarks>
public sealed class WebhookProcessor(
    IServiceScopeFactory scopeFactory,
    WebhookRetryPolicy retryPolicy,
    TimeProvider timeProvider,
    ILogger<WebhookProcessor> logger)
{
    public const int DefaultBatchSize = 20;

    /// <summary>
    /// How long a row may sit in Processing before <see cref="ReclaimStalledAsync"/> takes it
    /// back.
    /// </summary>
    /// <remarks>
    /// Generous on purpose. The cost of being wrong in one direction is a stalled event that
    /// waits five extra minutes; in the other, it is two workers applying the same event
    /// concurrently because the first one was merely slow, not dead. Asymmetric costs deserve
    /// an asymmetric timeout.
    /// </remarks>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Claims and applies up to <paramref name="batchSize"/> due events.</summary>
    public async Task<WebhookDrainSummary> DrainAsync(
        int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
    {
        var dueIds = await FindDueEventIdsAsync(batchSize, cancellationToken);

        if (dueIds.Count == 0)
        {
            return WebhookDrainSummary.Empty;
        }

        var processed = 0;
        var skipped = 0;
        var retrying = 0;
        var deadLettered = 0;
        var lostRace = 0;
        var abandoned = 0;

        foreach (var id in dueIds)
        {
            var outcome = await ProcessOneAsync(id, cancellationToken);

            switch (outcome)
            {
                case WebhookProcessingOutcome.Processed: processed++; break;
                case WebhookProcessingOutcome.Skipped: skipped++; break;
                case WebhookProcessingOutcome.Retrying: retrying++; break;
                case WebhookProcessingOutcome.DeadLettered: deadLettered++; break;
                case WebhookProcessingOutcome.Abandoned: abandoned++; break;
                default: lostRace++; break;
            }

            // Checked between events, never inside one. A shutdown should stop us taking on
            // new work; it must not interrupt an event whose outcome is half-recorded.
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return new WebhookDrainSummary(
            dueIds.Count, processed, skipped, retrying, deadLettered, lostRace, abandoned);
    }

    /// <summary>
    /// Returns rows stuck in Processing to Pending so they can be picked up again.
    /// </summary>
    /// <remarks>
    /// THE FAILURE THIS EXISTS FOR: a worker claims a row, sets it to Processing, and then
    /// dies — pod evicted, machine rebooted, process OOM-killed. Nothing is left to mark the
    /// row failed, because the code that would have done so was in the process that died. The
    /// row is now Processing forever: invisible to the queue query, never retried, never dead
    /// -lettered, and completely silent. This is the single most common way a queue worker
    /// loses messages, and it cannot be fixed inside the worker that fails — only by something
    /// that notices afterwards.
    ///
    /// NOTE WHAT IS NOT RESET: AttemptCount. A row whose handler reliably kills its own worker
    /// would otherwise be reclaimed, retried, kill the worker again, and loop — with the
    /// attempt counter back at zero each time, so it could never dead-letter. Counting attempts
    /// on CLAIM rather than on failure is what makes the budget survive a process death, and
    /// preserving it here is what makes the budget mean anything.
    /// </remarks>
    public async Task<int> ReclaimStalledAsync(
        TimeSpan? stallTimeout = null,
        CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        var cutoff = timeProvider.GetUtcNow() - (stallTimeout ?? DefaultStallTimeout);

        // A set-based UPDATE rather than loading the rows: there is nothing to decide per row,
        // and a reaper that loads what it is about to overwrite is doing work for no reason.
        var reclaimed = await db.WebhookEvents
            .Where(e =>
                e.Status == WebhookProcessingStatus.Processing
                && e.LastAttemptAt != null
                && e.LastAttemptAt < cutoff)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(e => e.Status, WebhookProcessingStatus.Pending)

                    // Due immediately. The usual cause is a deploy or an eviction, where the
                    // event itself is innocent and should resume at once; AttemptCount is what
                    // stops a genuinely poisonous row from spinning.
                    .SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null)
                    .SetProperty(
                        e => e.LastError,
                        "Reclaimed by the stalled-row sweep: the worker that claimed this row " +
                        "never recorded an outcome."),
                cancellationToken);

        if (reclaimed > 0)
        {
            // Warning, not Information. Every one of these is a worker that died mid-event.
            // One is a deploy. A steady trickle is a crash loop somebody should find.
            logger.LogWarning(
                "Reclaimed {Count} webhook event(s) stuck in Processing for longer than " +
                "{StallTimeout}.",
                reclaimed,
                stallTimeout ?? DefaultStallTimeout);
        }

        return reclaimed;
    }

    private async Task<List<Guid>> FindDueEventIdsAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        var now = timeProvider.GetUtcNow();

        return await db.WebhookEvents
            .AsNoTracking()
            .Where(e =>
                e.Status == WebhookProcessingStatus.Pending
                && (e.NextAttemptAt == null || e.NextAttemptAt <= now))

            // ORDERED BY WHEN STRIPE CREATED THE EVENT, not by when it reached us. Those are
            // different orders whenever a delivery has been retried, and applying a stale
            // `trialing` after a fresh `active` is how a paying customer loses access.
            //
            // This is a best effort and NOT the ordering guarantee. It only orders events
            // that happen to be due in the same pass; an older event can still arrive hours
            // after a newer one was already processed, in which case no sort can help. The
            // actual defence is the per-entity high-water mark in step 4 — this sort just
            // means the common case does not need it.
            .OrderBy(e => e.EventCreatedAt)
            .ThenBy(e => e.ReceivedAt)
            .Select(e => e.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    private async Task<WebhookProcessingOutcome> ProcessOneAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        // Resolved from THIS scope, not captured in the constructor: handlers will need their
        // own DbContext in step 4, and a handler holding a context from a different scope than
        // the one recording the outcome is two units of work pretending to be one.
        var registry = scope.ServiceProvider.GetRequiredService<WebhookEventHandlerRegistry>();

        var now = timeProvider.GetUtcNow();

        // ===== THE CLAIM =====
        //
        // One UPDATE, conditional on the row still being Pending. If another worker got there
        // first the WHERE matches nothing, zero rows are affected, and we walk away.
        //
        // WHY NOT WebhookEvent.BeginAttempt, which expresses exactly this transition in the
        // domain: because it would have to be load, mutate, SaveChanges — three steps with a
        // gap between reading the status and writing it. The entity's optimistic concurrency
        // token closes that gap on SQL Server, but only there, and the resulting
        // DbUpdateConcurrencyException is awkward to provoke in a test, so the most important
        // branch in this class would be the least covered one. A status-guarded UPDATE is
        // atomic on every engine and its "did I win?" answer is a row count.
        //
        // The cost is real and worth naming: this duplicates BeginAttempt's field changes in
        // query form, so the two can drift. WebhookProcessorTests pins them against each other
        // for exactly that reason.
        var claimed = await db.WebhookEvents
            .Where(e => e.Id == id && e.Status == WebhookProcessingStatus.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(e => e.Status, WebhookProcessingStatus.Processing)
                    .SetProperty(e => e.AttemptCount, e => e.AttemptCount + 1)
                    .SetProperty(e => e.LastAttemptAt, (DateTimeOffset?)now)
                    .SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null),
                cancellationToken);

        if (claimed == 0)
        {
            // Debug, not Warning. In a multi-worker deployment this is the normal result of
            // two workers reading the same queue, and it means the mechanism is working.
            logger.LogDebug("Webhook event {InboxId} was already claimed by another worker.", id);

            return WebhookProcessingOutcome.LostRace;
        }

        var inboxEvent = await db.WebhookEvents.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

        if (inboxEvent is null)
        {
            logger.LogWarning("Webhook event {InboxId} disappeared after being claimed.", id);

            return WebhookProcessingOutcome.Vanished;
        }

        var outcome = await ApplyAsync(inboxEvent, registry, now, cancellationToken);

        // CancellationToken.None, deliberately. The work is done — or has failed — and this
        // save is what records which. Abandoning it on shutdown leaves the row in Processing
        // and the only thing that would notice is the stalled-row sweep, five minutes later.
        await db.SaveChangesAsync(CancellationToken.None);

        return outcome;
    }

    private async Task<WebhookProcessingOutcome> ApplyAsync(
        WebhookEvent inboxEvent,
        WebhookEventHandlerRegistry registry,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The promise made by the HTTP endpoint, kept here. A live-mode event was accepted and
        // stored rather than rejected, so that it would be visible as a row instead of buried
        // in Stripe's retry queue — and this is where it is refused. Skipped, not failed: there
        // is nothing to retry, the event is simply not ours to act on.
        if (inboxEvent.IsLiveMode)
        {
            logger.LogCritical(
                "Refusing to apply LIVE MODE webhook event {StripeEventId} ({EventType}). A " +
                "live webhook endpoint is pointed at this test-mode deployment.",
                inboxEvent.StripeEventId,
                inboxEvent.EventType);

            inboxEvent.MarkSkipped(
                now,
                "Live mode event refused: Meterly is a test-mode reference project.");

            return WebhookProcessingOutcome.Skipped;
        }

        var handler = registry.Find(inboxEvent.EventType);

        if (handler is null)
        {
            // Information. Subscribing an endpoint to more event types than you handle is
            // normal and harmless, and the row records the decision either way.
            logger.LogInformation(
                "No handler for webhook event {StripeEventId} of type {EventType}; skipping.",
                inboxEvent.StripeEventId,
                inboxEvent.EventType);

            inboxEvent.MarkSkipped(now, $"No handler is registered for '{inboxEvent.EventType}'.");

            return WebhookProcessingOutcome.Skipped;
        }

        try
        {
            var result = await handler.HandleAsync(inboxEvent, cancellationToken);

            if (result.WasApplied)
            {
                inboxEvent.MarkProcessed(now, result.RelatedObjectId);

                logger.LogInformation(
                    "Applied webhook event {StripeEventId} ({EventType}) on attempt {Attempt}.",
                    inboxEvent.StripeEventId,
                    inboxEvent.EventType,
                    inboxEvent.AttemptCount);

                return WebhookProcessingOutcome.Processed;
            }

            inboxEvent.MarkSkipped(now, result.Reason ?? "The handler declined to apply it.");

            return WebhookProcessingOutcome.Skipped;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A deploy, not a failure. Returned to Pending and due immediately so the next
            // worker picks it straight up.
            //
            // The honest cost: the attempt has already been counted, so a process that is
            // restarted repeatedly erodes an event's retry budget without anything actually
            // being wrong with the event. Accepted, because the alternative — decrementing the
            // counter — reintroduces the exact hole that counting on claim closed, namely a
            // row that can never run out of attempts because nothing survives to count them.
            logger.LogInformation(
                "Abandoned webhook event {StripeEventId} mid-flight during shutdown; it is " +
                "pending again and due immediately.",
                inboxEvent.StripeEventId);

            inboxEvent.MarkFailed("The worker shut down while this event was being applied.", now);

            return WebhookProcessingOutcome.Abandoned;
        }
        catch (Exception exception)
        {
            return RecordFailure(inboxEvent, exception, now);
        }
    }

    private WebhookProcessingOutcome RecordFailure(
        WebhookEvent inboxEvent,
        Exception exception,
        DateTimeOffset now)
    {
        // Type name and message, not the stack trace. The full exception goes to the logger,
        // which has somewhere to put it; LastError is shown in the admin list and read by
        // humans scanning for a pattern, and a column full of stack traces is a column nobody
        // reads. WebhookEvent.LastError truncates anyway, at 2,000 characters.
        var description = $"{exception.GetType().Name}: {exception.Message}";

        if (retryPolicy.ShouldDeadLetter(inboxEvent.AttemptCount))
        {
            inboxEvent.MarkDeadLettered(now, description);

            // Error, and it should page somebody. A dead-lettered billing event means a
            // customer's state and Stripe's state have diverged and nothing automatic will
            // bring them back together.
            logger.LogError(
                exception,
                "Dead-lettered webhook event {StripeEventId} ({EventType}) after " +
                "{AttemptCount} attempts. It will not be retried until a human requeues it.",
                inboxEvent.StripeEventId,
                inboxEvent.EventType,
                inboxEvent.AttemptCount);

            return WebhookProcessingOutcome.DeadLettered;
        }

        var delay = retryPolicy.GetRetryDelay(inboxEvent.AttemptCount, Random.Shared.NextDouble());

        inboxEvent.MarkFailed(description, now + delay);

        logger.LogWarning(
            exception,
            "Webhook event {StripeEventId} ({EventType}) failed on attempt {AttemptCount}; " +
            "retrying in {Delay}.",
            inboxEvent.StripeEventId,
            inboxEvent.EventType,
            inboxEvent.AttemptCount,
            delay);

        return WebhookProcessingOutcome.Retrying;
    }
}
