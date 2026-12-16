namespace Meterly.Core.Common;

/// <summary>
/// A half-open interval [Start, End) describing one billing cycle.
/// </summary>
/// <remarks>
/// WHY half-open: usage is attributed by timestamp, and a closed interval on both ends
/// double-counts the boundary instant. If January is [Jan 1 00:00, Feb 1 00:00) and
/// February is [Feb 1 00:00, Mar 1 00:00), a call at exactly Feb 1 00:00:00.000 belongs
/// to February and to February only. With inclusive ends it would be billed twice, and
/// that bug only shows up for customers whose cycle boundary lands on a round second —
/// which is all of them, because Stripe's period boundaries are whole seconds.
///
/// WHY this is a value object rather than two loose DateTimeOffsets: every usage query,
/// quota check and overage calculation takes a period, and a signature of
/// (DateTimeOffset, DateTimeOffset) can be called with the arguments swapped. The
/// constructor's ordering check makes that unrepresentable.
/// </remarks>
public readonly record struct BillingPeriod
{
    public BillingPeriod(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
        {
            throw new ArgumentException(
                $"Billing period end ({end:O}) must be strictly after start ({start:O}).",
                nameof(end));
        }

        Start = start;
        End = end;
    }

    /// <summary>Inclusive lower bound.</summary>
    public DateTimeOffset Start { get; }

    /// <summary>Exclusive upper bound.</summary>
    public DateTimeOffset End { get; }

    public bool Contains(DateTimeOffset instant) => instant >= Start && instant < End;

    public TimeSpan Duration => End - Start;
}
