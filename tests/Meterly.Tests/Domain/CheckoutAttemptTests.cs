using Meterly.Core.Checkout;
using Meterly.Core.Customers;

namespace Meterly.Tests.Domain;

public class CheckoutAttemptTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CheckoutAttempt NewAttempt() =>
        new(new Customer("buyer@example.com", "Buyer"), "pro-monthly", "price_test_123");

    // ===== What already works =====

    [Fact]
    public void A_new_attempt_starts_pending_with_no_session()
    {
        var attempt = NewAttempt();

        Assert.Equal(CheckoutAttemptStatus.Pending, attempt.Status);
        Assert.Null(attempt.StripeCheckoutSessionId);
        Assert.Null(attempt.SessionCreatedAt);
        Assert.False(attempt.IsTerminal);
    }

    [Fact]
    public void The_idempotency_key_is_derived_from_the_row_id()
    {
        // This is the property that makes a retry safe: the key is a function of state
        // that was committed before the first call, so it is identical on every retry.
        var attempt = NewAttempt();

        Assert.Equal($"checkout:{attempt.Id}", attempt.IdempotencyKey);
    }

    [Fact]
    public void Two_attempts_never_share_an_idempotency_key()
    {
        // The flip side: two genuinely separate purchases must NOT collide, or Stripe
        // returns the first session for the second purchase and the customer buys the
        // wrong plan.
        Assert.NotEqual(NewAttempt().IdempotencyKey, NewAttempt().IdempotencyKey);
    }

    [Fact]
    public void An_attempt_requires_a_plan_key_and_a_price_id()
    {
        var customer = new Customer("buyer@example.com", "Buyer");

        Assert.Throws<ArgumentException>(() => new CheckoutAttempt(customer, "", "price_x"));
        Assert.Throws<ArgumentException>(() => new CheckoutAttempt(customer, "pro-monthly", "  "));
        Assert.Throws<ArgumentNullException>(() => new CheckoutAttempt(null!, "pro-monthly", "price_x"));
    }

    [Fact]
    public void Completing_an_attempt_stamps_the_time_and_makes_it_terminal()
    {
        var attempt = NewAttempt();

        attempt.MarkCompleted(Now);

        Assert.Equal(CheckoutAttemptStatus.Completed, attempt.Status);
        Assert.Equal(Now, attempt.CompletedAt);
        Assert.True(attempt.IsTerminal);
    }

    [Fact]
    public void An_expired_attempt_is_terminal_but_was_never_completed()
    {
        var attempt = NewAttempt();

        attempt.MarkExpired();

        Assert.Equal(CheckoutAttemptStatus.Expired, attempt.Status);
        Assert.True(attempt.IsTerminal);
        Assert.Null(attempt.CompletedAt);
    }

    // ===== TODO(nisar): MarkSessionCreated =====

    [Fact]
    public void Recording_the_session_moves_the_attempt_forward()
    {
        var attempt = NewAttempt();

        attempt.MarkSessionCreated("cs_test_abc", Now);

        Assert.Equal(CheckoutAttemptStatus.SessionCreated, attempt.Status);
        Assert.Equal("cs_test_abc", attempt.StripeCheckoutSessionId);
        Assert.Equal(Now, attempt.SessionCreatedAt);

        // Still not terminal: the customer has not paid, they have merely been handed a
        // payment form. Treating this as a sale is how dashboards start lying.
        Assert.False(attempt.IsTerminal);
    }

    [Fact]
    public void Recording_the_same_session_twice_is_not_an_error()
    {
        // A retry whose first response was lost presents the same session id again,
        // because the idempotency key made Stripe return the original session. If this
        // throws, the retry path fails on success.
        var attempt = NewAttempt();

        attempt.MarkSessionCreated("cs_test_abc", Now);
        attempt.MarkSessionCreated("cs_test_abc", Now.AddSeconds(5));

        Assert.Equal("cs_test_abc", attempt.StripeCheckoutSessionId);

        // Your call, and worth a comment either way: does the second call move the
        // timestamp? The first one is when the session really came into existence.
        Assert.Equal(Now, attempt.SessionCreatedAt);
    }

    [Fact]
    public void A_second_different_session_id_is_refused()
    {
        // Two live sessions for one attempt means the idempotency key failed. Overwriting
        // discards the only handle we have on a session that can still charge a card.
        var attempt = NewAttempt();
        attempt.MarkSessionCreated("cs_test_first", Now);

        var error = Assert.Throws<InvalidOperationException>(
            () => attempt.MarkSessionCreated("cs_test_second", Now.AddSeconds(5)));

        // Both ids belong in the message: without them the log line cannot be acted on.
        Assert.Contains("cs_test_first", error.Message, StringComparison.Ordinal);
        Assert.Contains("cs_test_second", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_cannot_be_recorded_on_a_terminal_attempt()
    {
        var attempt = NewAttempt();
        attempt.MarkCompleted(Now);

        Assert.Throws<InvalidOperationException>(
            () => attempt.MarkSessionCreated("cs_test_late", Now.AddMinutes(1)));
    }

    // ===== TODO(nisar): Fail =====

    [Fact]
    public void Failing_an_attempt_records_the_reason()
    {
        var attempt = NewAttempt();

        attempt.Fail("Stripe returned 503 after 2 retries.", Now);

        Assert.Equal(CheckoutAttemptStatus.Failed, attempt.Status);
        Assert.Equal("Stripe returned 503 after 2 retries.", attempt.FailureReason);
        Assert.True(attempt.IsTerminal);
    }

    [Fact]
    public void A_failure_reason_longer_than_the_column_is_truncated_not_thrown()
    {
        // The save that records a failure must not itself fail. Losing the evidence at
        // the moment something goes wrong is the worst possible time to lose it.
        var attempt = NewAttempt();

        attempt.Fail(new string('x', 5_000), Now);

        Assert.NotNull(attempt.FailureReason);
        Assert.True(
            attempt.FailureReason!.Length <= 500,
            $"FailureReason must fit the 500-character column, was {attempt.FailureReason.Length}.");
    }

    [Fact]
    public void Failing_requires_an_actual_reason()
    {
        // "Failed" with no reason is a row that tells you something broke and nothing
        // else, which is the kind of data that makes an incident longer.
        var attempt = NewAttempt();

        Assert.ThrowsAny<ArgumentException>(() => attempt.Fail("   ", Now));
    }

    [Fact]
    public void Failing_a_completed_attempt_leaves_it_completed_but_records_the_reason()
    {
        // The sequence this guards: the webhook saying "completed" lands while our own
        // HTTP call is still timing out. During a refund conversation the state you need
        // to see is the one where money moved.
        var attempt = NewAttempt();
        attempt.MarkCompleted(Now);

        attempt.Fail("Our request to Stripe timed out after 30s.", Now.AddSeconds(30));

        Assert.Equal(CheckoutAttemptStatus.Completed, attempt.Status);
        Assert.Equal("Our request to Stripe timed out after 30s.", attempt.FailureReason);
        Assert.Null(attempt.FailedAt);
    }

    [Fact]
    public void The_first_failure_reason_wins()
    {
        // The first failure is the cause; everything after it is a consequence, and a
        // consequence overwriting the cause is how a root cause gets lost.
        var attempt = NewAttempt();

        attempt.Fail("Connection refused.", Now);
        attempt.Fail("Retry also failed.", Now.AddSeconds(5));

        Assert.Equal("Connection refused.", attempt.FailureReason);
        Assert.Equal(Now, attempt.FailedAt);
    }

    [Fact]
    public void A_replayed_session_id_is_accepted_even_on_a_failed_attempt()
    {
        // The slow-500 recovery: we gave up, then the retry's response finally arrives
        // carrying the id we had already recorded. Repeating a recorded fact is not wrong.
        var attempt = NewAttempt();
        attempt.MarkSessionCreated("cs_test_abc", Now);
        attempt.Fail("Timed out waiting for Stripe.", Now.AddSeconds(30));

        attempt.MarkSessionCreated("cs_test_abc", Now.AddSeconds(31));

        Assert.Equal(CheckoutAttemptStatus.Failed, attempt.Status);
        Assert.Equal(Now, attempt.SessionCreatedAt);
    }

    // ===== TODO(nisar): IsAbandonedAt =====

    [Fact(Skip = "TODO(nisar): implement CheckoutAttempt.IsAbandonedAt.")]
    public void A_pending_attempt_is_abandoned_quickly()
    {
        // Pending means an in-flight HTTP call. Thirty seconds of that is already wrong.
        var attempt = NewAttempt();
        var pendingWindow = TimeSpan.FromMinutes(5);
        var sessionWindow = TimeSpan.FromHours(24);

        Assert.False(attempt.IsAbandonedAt(Now.AddMinutes(1), pendingWindow, sessionWindow));
        Assert.True(attempt.IsAbandonedAt(Now.AddMinutes(10), pendingWindow, sessionWindow));
    }

    [Fact(Skip = "TODO(nisar): implement CheckoutAttempt.IsAbandonedAt.")]
    public void A_session_is_measured_from_when_it_was_created_not_when_the_row_was()
    {
        // The distinction that matters: the customer is sitting on Stripe's form, and the
        // clock that counts is the session's, not the row's.
        var attempt = NewAttempt();
        attempt.MarkSessionCreated("cs_test_abc", Now.AddMinutes(4));

        var pendingWindow = TimeSpan.FromMinutes(5);
        var sessionWindow = TimeSpan.FromHours(24);

        // Six minutes after the row was created — past the pending window, but the session
        // is four minutes old and the customer may well be typing their card number.
        Assert.False(attempt.IsAbandonedAt(Now.AddMinutes(6), pendingWindow, sessionWindow));

        Assert.True(attempt.IsAbandonedAt(Now.AddHours(25), pendingWindow, sessionWindow));
    }

    [Fact(Skip = "TODO(nisar): implement CheckoutAttempt.IsAbandonedAt.")]
    public void A_finished_attempt_is_never_abandoned_however_old_it_is()
    {
        var attempt = NewAttempt();
        attempt.MarkCompleted(Now);

        Assert.False(
            attempt.IsAbandonedAt(Now.AddYears(1), TimeSpan.FromMinutes(5), TimeSpan.FromHours(24)));
    }
}
