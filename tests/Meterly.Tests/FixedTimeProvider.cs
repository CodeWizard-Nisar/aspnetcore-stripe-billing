namespace Meterly.Tests;

/// <summary>
/// A clock the test moves by hand.
/// </summary>
/// <remarks>
/// Hand-written rather than taking a dependency on Microsoft.Extensions.TimeProvider.Testing,
/// because the whole of what is needed is one overridden method and the package would be a
/// third version number to keep aligned for no gain.
///
/// WHY A FAKE CLOCK IS NOT OPTIONAL FOR THIS PHASE: the webhook signature's replay defence is
/// a comparison against the current time. Tested against the real clock you can only ever
/// assert the happy path, because "this signature is six minutes old" is not a state you can
/// construct without either waiting six minutes or lying about the time. The interesting
/// assertions — accepted at 299 seconds, rejected at 301 — exist only if time is an argument.
/// </remarks>
public sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>A fixed, arbitrary instant. Deterministic so failures are reproducible.</summary>
    public static DateTimeOffset DefaultNow { get; } =
        new(2026, 3, 14, 9, 26, 53, TimeSpan.Zero);

    public static FixedTimeProvider AtDefault() => new(DefaultNow);
}
