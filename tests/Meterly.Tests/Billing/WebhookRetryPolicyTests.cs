using Meterly.Billing.Webhooks;

namespace Meterly.Tests.Billing;

/// <summary>
/// The retry ladder. Pure arithmetic, so it is pinned exactly.
/// </summary>
public sealed class WebhookRetryPolicyTests
{
    private static readonly WebhookRetryPolicy Policy = new();

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(5, 480)]
    public void The_delay_doubles_with_each_attempt(int attemptCount, int expectedSeconds)
    {
        // jitter: 1 gives the top of the range, which is the undiluted exponential value.
        var delay = Policy.GetRetryDelay(attemptCount, jitter: 1);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void Jitter_spreads_the_delay_across_the_upper_half_of_the_interval()
    {
        var floor = Policy.GetRetryDelay(attemptCount: 4, jitter: 0);
        var middle = Policy.GetRetryDelay(attemptCount: 4, jitter: 0.5);
        var ceiling = Policy.GetRetryDelay(attemptCount: 4, jitter: 1);

        // Equal jitter: half the computed delay, plus a random share of the other half. So the
        // result is always in [delay/2, delay] — unmistakably still exponential, and never
        // instant, which full jitter (0 to delay) would allow.
        Assert.Equal(TimeSpan.FromSeconds(120), floor);
        Assert.Equal(TimeSpan.FromSeconds(180), middle);
        Assert.Equal(TimeSpan.FromSeconds(240), ceiling);
    }

    [Fact]
    public void Jitter_is_what_stops_a_thundering_herd()
    {
        // Fifty handlers failing in the same second — a database blip, a downstream 500 — all
        // on the same attempt number. On a pure exponential schedule every one of them becomes
        // due at the identical instant and the retry arrives as a synchronised wave against a
        // service that is already struggling. The spread is the whole defence.
        var delays = Enumerable
            .Range(0, 50)
            .Select(i => Policy.GetRetryDelay(attemptCount: 5, jitter: i / 49.0))
            .Distinct()
            .ToList();

        Assert.True(delays.Count > 40, $"Expected the delays to be spread out, got {delays.Count} distinct values.");
    }

    [Fact]
    public void The_delay_is_capped_rather_than_doubling_forever()
    {
        var policy = new WebhookRetryPolicy { MaxDelay = TimeSpan.FromHours(1) };

        // Attempt 20 uncapped would be 30s * 2^19, which is about six months. An event that
        // will be retried six months from now is lost, so the ladder stops climbing.
        var delay = policy.GetRetryDelay(attemptCount: 20, jitter: 1);

        Assert.Equal(TimeSpan.FromHours(1), delay);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(int.MinValue)]
    public void A_nonsensical_attempt_count_still_yields_the_first_delay(int attemptCount)
    {
        // Clamped rather than throwing. This is only ever called while recording why something
        // else already failed, and an exception here would replace a useful error with a
        // useless one.
        var delay = Policy.GetRetryDelay(attemptCount, jitter: 1);

        Assert.Equal(Policy.FirstDelay, delay);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(double.NaN)]
    public void An_out_of_range_jitter_value_does_not_throw(double jitter)
    {
        var delay = Policy.GetRetryDelay(attemptCount: 3, jitter);

        // Math.Clamp sends NaN to the lower bound, so the worst case is the floor of the
        // interval rather than a negative or absurd delay.
        Assert.InRange(delay, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));
    }

    [Fact]
    public void Dead_lettering_begins_at_the_attempt_limit_not_after_it()
    {
        var policy = new WebhookRetryPolicy { MaxAttempts = 3 };

        Assert.False(policy.ShouldDeadLetter(1));
        Assert.False(policy.ShouldDeadLetter(2));

        // The THIRD failure gives up, rather than scheduling a fourth attempt. MaxAttempts is
        // the number of tries, not the number of retries — an off-by-one here is the difference
        // between eight attempts and nine, which matters only in that the test and the comment
        // should agree with the code.
        Assert.True(policy.ShouldDeadLetter(3));
        Assert.True(policy.ShouldDeadLetter(4));
    }

    [Fact]
    public void The_default_ladder_finishes_inside_a_working_day()
    {
        // A sanity check on the defaults as a whole rather than on any single value. The point
        // of the cap and the attempt limit together is that an event either succeeds or
        // becomes a human's problem within hours, not days — if this total ever grows to
        // something nobody would wait for, the defaults have drifted from their purpose.
        var policy = new WebhookRetryPolicy();

        var total = Enumerable
            .Range(1, policy.MaxAttempts)
            .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + policy.GetRetryDelay(attempt, jitter: 1));

        Assert.InRange(total, TimeSpan.FromMinutes(30), TimeSpan.FromHours(8));
    }
}
