using Meterly.Core.Integration;

namespace Meterly.Tests.Domain;

/// <summary>
/// The inbox row's lifecycle. All of these pass today — the behaviour they pin is what
/// Phase 3's dispatcher will be built on top of.
/// </summary>
public class WebhookInboxTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);

    private static WebhookEvent Received() => new(
        stripeEventId: "evt_test_123",
        eventType: "invoice.paid",
        payload: """{"id":"evt_test_123","object":"event"}""",
        eventCreatedAt: Now.AddSeconds(-2),
        receivedAt: Now,
        apiVersion: "2025-11-17.clover",
        isLiveMode: false);

    [Fact]
    public void A_received_event_starts_pending_and_unprocessed()
    {
        var evt = Received();

        Assert.Equal(WebhookProcessingStatus.Pending, evt.Status);
        Assert.Null(evt.ProcessedAt);
        Assert.Equal(0, evt.AttemptCount);
        Assert.False(evt.IsTerminal);
    }

    [Fact]
    public void The_created_timestamp_is_distinct_from_the_received_timestamp()
    {
        // The gap between these two IS the out-of-order problem. Ordering by arrival
        // instead of by creation is the bug this field pair exists to make visible.
        var evt = Received();

        Assert.NotEqual(evt.EventCreatedAt, evt.ReceivedAt);
        Assert.True(evt.EventCreatedAt < evt.ReceivedAt);
    }

    [Fact]
    public void Attempts_are_counted_on_claim_not_on_failure()
    {
        // WHY: a worker killed mid-processing (pod evicted, machine rebooted) never runs
        // its failure path. If the counter only moved on a caught exception, such a row
        // would retry forever with AttemptCount stuck at 0 and would never dead-letter.
        var evt = Received();

        evt.BeginAttempt(Now);

        Assert.Equal(1, evt.AttemptCount);
        Assert.Equal(WebhookProcessingStatus.Processing, evt.Status);
        Assert.Equal(Now, evt.LastAttemptAt);
    }

    [Fact]
    public void A_failed_attempt_returns_to_pending_with_a_retry_time()
    {
        var evt = Received();
        evt.BeginAttempt(Now);

        evt.MarkFailed("Deadlock victim", retryAt: Now.AddMinutes(1));

        Assert.Equal(WebhookProcessingStatus.Pending, evt.Status);
        Assert.Equal(Now.AddMinutes(1), evt.NextAttemptAt);
        Assert.Equal("Deadlock victim", evt.LastError);
        Assert.False(evt.IsTerminal);
    }

    [Fact]
    public void Success_clears_the_error_and_is_terminal()
    {
        var evt = Received();
        evt.BeginAttempt(Now);
        evt.MarkFailed("transient", Now.AddMinutes(1));
        evt.BeginAttempt(Now.AddMinutes(1));

        evt.MarkProcessed(Now.AddMinutes(1), relatedObjectId: "sub_123");

        Assert.Equal(WebhookProcessingStatus.Processed, evt.Status);
        Assert.Null(evt.LastError);
        Assert.Equal("sub_123", evt.RelatedObjectId);
        Assert.True(evt.IsTerminal);
        Assert.Equal(2, evt.AttemptCount);
    }

    [Fact]
    public void Skipped_is_distinct_from_processed_and_keeps_the_reason()
    {
        // "We applied it" and "we correctly chose not to apply it" must not look
        // identical in the database. The first question in any billing incident is "did
        // we act on this event?", and Skipped answers it with a reason attached.
        var evt = Received();
        evt.BeginAttempt(Now);

        evt.MarkSkipped(Now, "Stale: event created before LastSyncedEventAt.");

        Assert.Equal(WebhookProcessingStatus.Skipped, evt.Status);
        Assert.Contains("Stale", evt.LastError, StringComparison.Ordinal);
        Assert.True(evt.IsTerminal);
    }

    [Fact]
    public void Dead_lettering_is_terminal_but_requeueable_by_a_human()
    {
        var evt = Received();
        evt.BeginAttempt(Now);

        evt.MarkDeadLettered(Now, "Handler threw 5 times: NullReferenceException");
        Assert.Equal(WebhookProcessingStatus.DeadLettered, evt.Status);
        Assert.True(evt.IsTerminal);

        // After a human fixes the handler, the stored payload makes replay possible.
        // THIS is why the raw body is kept: you can only replay what you still have.
        evt.Requeue();

        Assert.Equal(WebhookProcessingStatus.Pending, evt.Status);
        Assert.Null(evt.ProcessedAt);
        Assert.False(evt.IsTerminal);
    }

    [Fact]
    public void Errors_are_truncated_so_one_stack_trace_cannot_bloat_the_table()
    {
        var evt = Received();
        evt.BeginAttempt(Now);

        evt.MarkFailed(new string('x', 5_000), Now.AddMinutes(1));

        Assert.Equal(2_000, evt.LastError!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Refuses_to_store_an_event_with_no_id(string eventId)
    {
        // The id is the exactly-once key. A row without one cannot be deduplicated, so it
        // must never reach the table.
        Assert.ThrowsAny<ArgumentException>(() => new WebhookEvent(
            eventId, "invoice.paid", "{}", Now, Now, null, false));
    }

    [Fact]
    public void Refuses_to_store_an_event_with_no_payload()
    {
        // No payload means no replay, which defeats the point of the inbox.
        Assert.ThrowsAny<ArgumentException>(() => new WebhookEvent(
            "evt_1", "invoice.paid", "", Now, Now, null, false));
    }
}
