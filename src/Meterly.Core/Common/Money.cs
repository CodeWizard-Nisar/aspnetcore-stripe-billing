namespace Meterly.Core.Common;

/// <summary>
/// An amount of money, held as integer minor units (cents for USD).
/// </summary>
/// <remarks>
/// WHY minor units instead of a decimal number of dollars:
///
/// 1. It is what Stripe uses. Every amount on the Stripe API is an integer in the
///    currency's smallest unit — $29.00 is <c>2900</c>. If your domain stores 29.00m
///    and multiplies by 100 at the boundary, you have added a rounding decision to
///    every single call, and rounding decisions in billing produce invoices that are
///    off by a cent, which customers notice and finance teams escalate.
///
/// 2. Overage pricing makes fractional-cent arithmetic unavoidable. At $0.001 per
///    call, 1,500 calls is $1.50 — but 1 call is a tenth of a cent, which is not a
///    representable charge. Deciding *where* that rounding happens (per call, per
///    batch, or at period end on the summed total) is a billing policy decision.
///    Integer minor units force that decision to be explicit and auditable instead
///    of hiding inside IEEE-754 behaviour.
///
/// 3. Never use <c>double</c> or <c>float</c> for money. 0.1 + 0.2 != 0.3 in binary
///    floating point, and a billing system that drifts by a fraction of a cent per
///    operation will not balance against Stripe at reconciliation time (Phase 5).
///
/// This is a readonly record struct so equality is by value and there is no
/// allocation — these get created in tight loops when summing usage.
/// </remarks>
public readonly record struct Money
{
    public Money(long amountMinor, string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);

        if (currency.Length != 3)
        {
            throw new ArgumentException("Currency must be a 3-letter ISO-4217 code.", nameof(currency));
        }

        AmountMinor = amountMinor;

        // Stripe reports currency codes lowercase ("usd"); humans write them uppercase.
        // Normalising on construction means two Money values that mean the same thing
        // compare equal, which matters because this is a record struct.
        Currency = currency.ToUpperInvariant();
    }

    /// <summary>The amount in the currency's smallest unit. 2900 == $29.00.</summary>
    public long AmountMinor { get; }

    /// <summary>ISO-4217 code, always uppercase.</summary>
    public string Currency { get; }

    public static Money Usd(long amountMinor) => new(amountMinor, "USD");

    public static Money ZeroIn(string currency) => new(0, currency);

    public bool IsZero => AmountMinor == 0;

    // TODO(nisar): implement Add and Subtract (the bodies, the signatures are here).
    //
    // Hint: the arithmetic is one line. The interesting part is the guard. Adding USD to
    // EUR is not a conversion problem, it is a bug — there is no sane exchange rate to
    // pick at this layer, and picking one silently produces a wrong invoice. Throw an
    // InvalidOperationException naming BOTH currencies, so the stack trace tells you
    // which two amounts got mixed rather than just that something did.
    //
    // Then consider the edge case the tests will push on: what is the correct currency
    // for the result when one side is zero? A Money.ZeroIn("USD") added to €10 is
    // arguably €10 rather than an error, and sums over an empty collection have to start
    // somewhere. Decide whether you special-case zero, and write down why — there is a
    // defensible answer both ways, but only one of them survives
    // `invoices.Aggregate(Money.ZeroIn("USD"), ...)` over a customer who pays in euros.
    //
    // (tests/Meterly.Tests/Domain/MoneyTests.cs is the spec; its facts are Skip-ed.)

    public Money Add(Money other)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

    public Money Subtract(Money other)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

    public static Money operator +(Money left, Money right) => left.Add(right);

    public static Money operator -(Money left, Money right) => left.Subtract(right);

    /// <summary>
    /// Formats for display. WHY InvariantCulture is wrong here and the caller must pass
    /// a culture: "$29.00" vs "29,00 €" is a presentation concern, and a billing figure
    /// rendered with the server's accidental locale is a support ticket.
    /// </summary>
    public override string ToString() => $"{AmountMinor / 100m:0.00} {Currency}";
}
