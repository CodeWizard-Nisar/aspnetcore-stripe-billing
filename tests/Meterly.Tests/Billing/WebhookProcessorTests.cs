using Meterly.Billing.Webhooks;
using Meterly.Core.Integration;

namespace Meterly.Tests.Billing;

/// <summary>
/// The inbox drain, against a real relational engine with a clock the test owns.
/// </summary>
public sealed class WebhookProcessorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_event_with_no_handler_is_skipped_with_the_reason_recorded()
    {
        using var harness = new WebhookProcessorHarness();

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_nohandler", "charge.captured"));

        var summary = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(1, summary.Skipped);

        var row = await harness.GetAsync("evt_nohandler");

        // Skipped and TERMINAL. Not failed, not retried: nothing about an unhandled event type
        // will be different in thirty seconds, and retrying it forever is how a worker spends
        // its whole budget on events it was never going to apply.
        Assert.Equal(WebhookProcessingStatus.Skipped, row.Status);
        Assert.True(row.IsTerminal);
        Assert.Contains("charge.captured", row.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handled_event_is_processed_and_keeps_the_related_object_id()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            OnHandle = _ => WebhookHandlerResult.Applied("in_1QxTest"),
        };

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_handled"));

        var summary = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(1, summary.Processed);
        Assert.Equal(["evt_handled"], handler.Handled);

        var row = await harness.GetAsync("evt_handled");

        Assert.Equal(WebhookProcessingStatus.Processed, row.Status);
        Assert.Equal(harness.Now, row.ProcessedAt);
        Assert.Null(row.LastError);

        // Captured so the admin timeline can show a subscription's events without re-parsing
        // every stored payload looking for ids.
        Assert.Equal("in_1QxTest", row.RelatedObjectId);
    }

    [Fact]
    public async Task A_handler_that_declines_produces_skipped_with_its_own_reason()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            OnHandle = _ => WebhookHandlerResult.Skipped("Stale: a newer event was already applied."),
        };

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_declined"));

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        var row = await harness.GetAsync("evt_declined");

        // "We correctly chose not to apply it" is a different fact from "we applied it", and
        // the reason is the only record of which. This is the shape step 4's ordering guard
        // reports in.
        Assert.Equal(WebhookProcessingStatus.Skipped, row.Status);
        Assert.Equal("Stale: a newer event was already applied.", row.LastError);
    }

    [Fact]
    public async Task A_processed_event_is_never_handled_twice()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid");

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_once"));

        await harness.Processor.DrainAsync(cancellationToken: Ct);
        await harness.Processor.DrainAsync(cancellationToken: Ct);
        await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Single(handler.Handled);
    }

    [Fact]
    public async Task The_claim_sets_exactly_what_BeginAttempt_sets()
    {
        WebhookProcessingStatus? statusDuringHandling = null;
        var attemptCountDuringHandling = -1;
        DateTimeOffset? lastAttemptDuringHandling = null;
        DateTimeOffset? nextAttemptDuringHandling = null;

        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            // Observed from INSIDE the handler, the only moment the claim is visible: by the
            // time DrainAsync returns, the outcome has overwritten Status.
            Observe = e =>
            {
                statusDuringHandling = e.Status;
                attemptCountDuringHandling = e.AttemptCount;
                lastAttemptDuringHandling = e.LastAttemptAt;
                nextAttemptDuringHandling = e.NextAttemptAt;
            },
        };

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_claim"));

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        // THE DRIFT PIN. The processor claims with a status-guarded UPDATE instead of calling
        // WebhookEvent.BeginAttempt, because the UPDATE is atomic and the domain method is not.
        // The cost of that choice is two definitions of one transition, so this asserts they
        // still agree: whatever BeginAttempt does to an entity in memory is what the SQL does
        // to the row. Change one without the other and this fails.
        var expected = WebhookProcessorHarness.Event("evt_expected");
        expected.BeginAttempt(harness.Now);

        Assert.Equal(expected.Status, statusDuringHandling);
        Assert.Equal(expected.AttemptCount, attemptCountDuringHandling);
        Assert.Equal(expected.LastAttemptAt, lastAttemptDuringHandling);
        Assert.Equal(expected.NextAttemptAt, nextAttemptDuringHandling);
    }

    [Fact]
    public async Task A_failing_handler_returns_the_row_to_pending_with_a_future_retry()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            ThrowOnHandle = new InvalidOperationException("the downstream API is down"),
        };

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_failing"));

        var summary = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(1, summary.Retrying);

        var row = await harness.GetAsync("evt_failing");

        Assert.Equal(WebhookProcessingStatus.Pending, row.Status);
        Assert.False(row.IsTerminal);
        Assert.Equal(1, row.AttemptCount);
        Assert.NotNull(row.NextAttemptAt);
        Assert.True(row.NextAttemptAt > harness.Now);

        // The type name and the message, not the stack trace. This column is read by a human
        // scanning the admin list for a pattern; the full exception went to the logger.
        Assert.Equal(
            "InvalidOperationException: the downstream API is down",
            row.LastError);
    }

    [Fact]
    public async Task An_event_whose_retry_time_has_not_arrived_is_left_alone()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            ThrowOnHandle = new InvalidOperationException("boom"),
        };

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_backoff"));

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        var afterFailure = await harness.GetAsync("evt_backoff");

        // One second before it is due: not picked up, and the handler is not called again.
        harness.Now = afterFailure.NextAttemptAt!.Value.AddSeconds(-1);

        var tooEarly = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(0, tooEarly.Considered);
        Assert.Single(handler.Handled);

        // One second after: picked up.
        harness.Now = afterFailure.NextAttemptAt!.Value.AddSeconds(1);

        var dueNow = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(1, dueNow.Considered);
        Assert.Equal(2, handler.Handled.Count);
    }

    [Fact]
    public async Task A_handler_that_always_fails_is_dead_lettered_once_the_attempts_run_out()
    {
        var policy = new WebhookRetryPolicy { MaxAttempts = 3 };

        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            ThrowOnHandle = new InvalidOperationException("permanently broken"),
        };

        using var harness = new WebhookProcessorHarness(policy, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_poison"));

        WebhookEvent row;

        // Drain, jump the clock to whenever the row says it is next due, repeat. Reading the
        // retry time off the row rather than computing it keeps the test independent of the
        // jitter the policy applies.
        for (var attempt = 1; attempt <= policy.MaxAttempts; attempt++)
        {
            await harness.Processor.DrainAsync(cancellationToken: Ct);

            row = await harness.GetAsync("evt_poison");

            if (row.NextAttemptAt is { } due)
            {
                harness.Now = due;
            }
        }

        row = await harness.GetAsync("evt_poison");

        Assert.Equal(WebhookProcessingStatus.DeadLettered, row.Status);
        Assert.Equal(policy.MaxAttempts, row.AttemptCount);
        Assert.Equal(policy.MaxAttempts, handler.Handled.Count);

        // No retry time. It is out of the queue entirely, which is the point: a poison row must
        // stop consuming worker passes that everything behind it is waiting for.
        Assert.Null(row.NextAttemptAt);

        // And it stays out, however long the clock runs on.
        harness.Now = harness.Now.AddDays(7);

        var afterwards = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(0, afterwards.Considered);
        Assert.Equal(policy.MaxAttempts, handler.Handled.Count);
    }

    [Fact]
    public async Task A_dead_lettered_row_runs_again_once_a_human_requeues_it()
    {
        var policy = new WebhookRetryPolicy { MaxAttempts = 1 };

        var handler = new FakeWebhookEventHandler("invoice.paid")
        {
            ThrowOnHandle = new InvalidOperationException("broken until someone fixes it"),
        };

        using var harness = new WebhookProcessorHarness(policy, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_requeued"));

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(WebhookProcessingStatus.DeadLettered, (await harness.GetAsync("evt_requeued")).Status);

        // The human's half of dead-lettering: fix the cause, then put it back. Without this,
        // dead-lettering would just be a slower way of dropping the event.
        handler.ThrowOnHandle = null;

        await harness.RequeueAsync("evt_requeued");

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        var row = await harness.GetAsync("evt_requeued");

        Assert.Equal(WebhookProcessingStatus.Processed, row.Status);

        // The attempt count is NOT reset by a requeue, so the history of what it cost is still
        // on the row.
        Assert.Equal(2, row.AttemptCount);
    }

    [Fact]
    public async Task A_live_mode_event_is_refused_without_ever_reaching_a_handler()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid");

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(
            WebhookProcessorHarness.Event("evt_live", liveMode: true));

        var summary = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(1, summary.Skipped);

        // The promise step 1 and step 2 made, kept: the event was accepted and stored so it
        // would be visible as a row, and this is where it is refused. The handler — which is
        // registered for exactly this event type — is never called.
        Assert.Empty(handler.Handled);

        var row = await harness.GetAsync("evt_live");

        Assert.Equal(WebhookProcessingStatus.Skipped, row.Status);
        Assert.Contains("Live mode", row.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Events_are_claimed_in_the_order_stripe_created_them()
    {
        var handler = new FakeWebhookEventHandler("customer.subscription.updated");

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        var baseTime = harness.Now.AddMinutes(-10);

        // Seeded newest-first, so insertion order is the opposite of creation order. A
        // processor that simply took rows as they came would hand them over backwards.
        await harness.SeedAsync(
            WebhookProcessorHarness.Event("evt_third", "customer.subscription.updated", baseTime.AddMinutes(2)),
            WebhookProcessorHarness.Event("evt_first", "customer.subscription.updated", baseTime),
            WebhookProcessorHarness.Event("evt_second", "customer.subscription.updated", baseTime.AddMinutes(1)));

        await harness.Processor.DrainAsync(cancellationToken: Ct);

        // Stripe's created order, not arrival order. Applying a stale `trialing` after a fresh
        // `active` is how a paying customer loses access — this sort is what makes that the
        // uncommon case rather than the normal one. It is NOT the guarantee; step 4's
        // high-water mark is, because an older event can still arrive after a newer one was
        // already processed, and no sort within a batch can help with that.
        Assert.Equal(["evt_first", "evt_second", "evt_third"], handler.Handled);
    }

    [Fact]
    public async Task A_batch_limit_leaves_the_rest_for_the_next_pass()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid");

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(
            WebhookProcessorHarness.Event("evt_b1"),
            WebhookProcessorHarness.Event("evt_b2"),
            WebhookProcessorHarness.Event("evt_b3"));

        var first = await harness.Processor.DrainAsync(batchSize: 2, cancellationToken: Ct);

        Assert.Equal(2, first.Considered);
        Assert.Equal(2, handler.Handled.Count);

        var second = await harness.Processor.DrainAsync(batchSize: 2, cancellationToken: Ct);

        Assert.Equal(1, second.Considered);
        Assert.Equal(3, handler.Handled.Count);

        var third = await harness.Processor.DrainAsync(batchSize: 2, cancellationToken: Ct);

        Assert.False(third.DidWork);
    }

    [Fact]
    public async Task A_row_stuck_in_processing_past_the_timeout_is_reclaimed()
    {
        var handler = new FakeWebhookEventHandler("invoice.paid");

        using var harness = new WebhookProcessorHarness(retryPolicy: null, handler);

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_stuck"));

        // A worker claimed it an hour ago and died. Nothing marked it failed, because the code
        // that would have done so was in the process that died — so without the sweep this row
        // is invisible to the queue query forever, never retried and never dead-lettered.
        await harness.MarkStuckAsync("evt_stuck", harness.Now.AddHours(-1));

        Assert.Equal(0, (await harness.Processor.DrainAsync(cancellationToken: Ct)).Considered);

        var reclaimed = await harness.Processor.ReclaimStalledAsync(cancellationToken: Ct);

        Assert.Equal(1, reclaimed);

        var afterSweep = await harness.GetAsync("evt_stuck");

        Assert.Equal(WebhookProcessingStatus.Pending, afterSweep.Status);
        Assert.Null(afterSweep.NextAttemptAt);

        // And now it drains normally.
        await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.Equal(["evt_stuck"], handler.Handled);
    }

    [Fact]
    public async Task Reclaiming_does_not_reset_the_attempt_count()
    {
        using var harness = new WebhookProcessorHarness();

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_budget"));
        await harness.MarkStuckAsync("evt_budget", harness.Now.AddHours(-1), attemptCount: 5);

        await harness.Processor.ReclaimStalledAsync(cancellationToken: Ct);

        var row = await harness.GetAsync("evt_budget");

        // THE WHOLE POINT OF COUNTING ON CLAIM. A row whose handler reliably kills its worker
        // would otherwise be reclaimed with a fresh budget every time, retried, kill the worker
        // again, and loop forever without ever being able to dead-letter. Preserving the count
        // across a process death is what makes the budget mean anything.
        Assert.Equal(5, row.AttemptCount);
    }

    [Fact]
    public async Task A_row_claimed_recently_is_left_alone_by_the_sweep()
    {
        using var harness = new WebhookProcessorHarness();

        await harness.SeedAsync(WebhookProcessorHarness.Event("evt_busy"));

        // Claimed thirty seconds ago: almost certainly a worker that is merely slow, not dead.
        await harness.MarkStuckAsync("evt_busy", harness.Now.AddSeconds(-30));

        var reclaimed = await harness.Processor.ReclaimStalledAsync(cancellationToken: Ct);

        // Reclaiming it would mean two workers applying the same event at the same time, which
        // is strictly worse than the event waiting. The timeout is generous for exactly this
        // reason — the costs of being wrong are asymmetric.
        Assert.Equal(0, reclaimed);
        Assert.Equal(WebhookProcessingStatus.Processing, (await harness.GetAsync("evt_busy")).Status);
    }

    [Fact]
    public async Task An_empty_inbox_does_no_work()
    {
        using var harness = new WebhookProcessorHarness();

        var summary = await harness.Processor.DrainAsync(cancellationToken: Ct);

        Assert.False(summary.DidWork);
        Assert.Equal(WebhookDrainSummary.Empty, summary);
        Assert.Empty(await harness.AllAsync());
    }
}
