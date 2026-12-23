namespace Meterly.Billing.Webhooks;

/// <summary>
/// How long to wait before retrying a failed event, and when to give up.
/// </summary>
/// <remarks>
/// A SEPARATE TYPE RATHER THAN NUMBERS IN THE PROCESSOR, because this is the part everybody
/// gets wrong and therefore the part that must be readable and testable on its own. Retry
/// timing is not a detail: too eager and you turn a downstream outage into a self-inflicted
/// denial of service; too slow and a customer's subscription sits unactivated for an hour
/// after a transient blip.
///
/// NOTE WHAT THESE RETRIES ARE AND ARE NOT. Stripe has its own retry schedule for DELIVERY,
/// running for up to three days, and that one is not ours to configure. This schedule governs
/// PROCESSING, after we have already accepted the event and returned 200. As far as Stripe is
/// concerned the delivery succeeded, so nothing here is visible to them — which is exactly why
/// a row that fails forever fails silently unless something gives up on it deliberately.
/// </remarks>
public sealed class WebhookRetryPolicy
{
    /// <summary>
    /// How many attempts an event gets before it is dead-lettered.
    /// </summary>
    /// <remarks>
    /// WHY THERE IS A LIMIT AT ALL, when a billing event is important enough that you never
    /// want to drop it: the alternative to giving up is retrying forever, and an event that
    /// fails deterministically — a handler bug, a payload shape the code cannot read, a
    /// customer row deleted out from under it — will fail on attempt ten thousand exactly as
    /// it failed on attempt one. All the retries buy is log noise and a worker spending its
    /// budget on a row that cannot succeed, while everything behind it waits.
    ///
    /// Dead-lettering is not dropping the event. The row keeps its payload, its error and its
    /// attempt count; it stops being retried and starts being somebody's problem. The point
    /// is to convert an invisible infinite loop into a visible queue of things a human must
    /// decide about, which is why step 6's admin screen and its requeue button are part of
    /// this mechanism rather than a nicety on top of it.
    /// </remarks>
    public int MaxAttempts { get; init; } = 8;

    /// <summary>The delay after the first failure. Doubles from here.</summary>
    public TimeSpan FirstDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The ceiling on the backoff.
    /// </summary>
    /// <remarks>
    /// Without a cap, doubling reaches absurd delays quickly — the eighth retry of a 30s base
    /// would be over an hour, the fifteenth over four days — and a billing event that will be
    /// retried four days from now is, for every practical purpose, lost. The cap keeps the
    /// whole ladder inside a window a person might still be awake for.
    /// </remarks>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromHours(1);

    public bool ShouldDeadLetter(int attemptCount) => attemptCount >= MaxAttempts;

    /// <summary>
    /// The delay before the next attempt, given how many attempts have already been made.
    /// </summary>
    /// <param name="attemptCount">
    /// Attempts made so far, including the one that just failed. One means "the first attempt
    /// failed", so the result is <see cref="FirstDelay"/> before jitter.
    /// </param>
    /// <param name="jitter">
    /// A value in [0, 1], normally Random.Shared.NextDouble().
    /// </param>
    /// <remarks>
    /// WHY JITTER IS NOT OPTIONAL, and why it is a parameter rather than a call to Random
    /// inside this method:
    ///
    /// The failure mode it prevents is the one that matters at scale. Handlers usually fail
    /// in groups — a database is briefly unreachable, a downstream API returns 500 for a
    /// minute — so fifty events fail within the same second and, on a pure exponential
    /// schedule, every one of them becomes due again at the same instant. The retry arrives
    /// as a synchronised thundering herd against a service that is already struggling, fails
    /// again together, and re-converges on the next slot. The system has built itself a
    /// metronome for hammering whatever is broken.
    ///
    /// Spreading each delay across a range breaks the synchronisation. This uses "equal
    /// jitter" — half the computed delay plus a random share of the other half — so the
    /// result lands in [delay/2, delay]: still unmistakably exponential, never instant.
    ///
    /// It is a parameter because a function that reaches for a random number internally
    /// cannot be tested. Passing 0 and 1 pins both ends of the range exactly, which is the
    /// only way to assert that the ladder is the shape it is supposed to be.
    /// </remarks>
    public TimeSpan GetRetryDelay(int attemptCount, double jitter)
    {
        // Clamped rather than validated: this is called on the failure path, and throwing
        // about an out-of-range jitter value while recording why something else broke would
        // replace a useful error message with a useless one.
        //
        // NaN is handled before the clamp, because Math.Clamp does NOT normalise it — every
        // comparison against NaN is false, so it is returned untouched. It then survives the
        // arithmetic below and reaches TimeSpan multiplication, which throws. A found bug: the
        // one input that makes this method throw is the one the clamp looked like it covered.
        jitter = double.IsNaN(jitter) ? 0 : Math.Clamp(jitter, 0, 1);

        // Clamped BEFORE the subtraction, not after. attemptCount - 1 on int.MinValue overflows
        // to int.MaxValue, so clamping the result would turn the smallest possible input into
        // the largest possible exponent — the exact opposite of the intent. Also a found bug.
        //
        // The ceiling of 16 keeps Math.Pow's result small enough that multiplying a TimeSpan by
        // it cannot overflow, which throws rather than saturating.
        var exponent = Math.Clamp(attemptCount, 1, 17) - 1;

        var uncapped = FirstDelay * Math.Pow(2, exponent);
        var capped = uncapped < MaxDelay ? uncapped : MaxDelay;

        var half = capped / 2;

        return half + (half * jitter);
    }
}
