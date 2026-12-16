using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Billing;

/// <summary>
/// A one-off purchase of extra API calls. $49 for 100,000 calls.
/// </summary>
/// <remarks>
/// WHY credit packs are a depleting balance rather than a quota bump: a quota bump
/// ("your limit is now 150,000") resets with the billing period and silently throws away
/// what the customer paid for. Credits are an asset they bought — they must survive the
/// period rollover and deplete only when consumed. That is a ledger, not a setting.
///
/// WHY the remaining balance is stored rather than derived from usage: deriving it means
/// every quota check sums the customer's entire usage history against every pack they
/// have ever bought, which is an unindexable query at the exact point in the request path
/// that must be fastest. The cost of storing it is that the stored value can drift from
/// the truth, which is precisely the kind of thing Phase 5's reconciliation exists to
/// detect rather than paper over.
/// </remarks>
public class CreditPack : Entity
{
    private CreditPack()
    {
        Currency = "USD";
    }

    public CreditPack(
        Customer customer,
        long callsPurchased,
        Money pricePaid,
        DateTimeOffset purchasedAt,
        DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(callsPurchased);

        CustomerId = customer.Id;
        Customer = customer;
        CallsPurchased = callsPurchased;
        CallsRemaining = callsPurchased;
        PricePaidMinor = pricePaid.AmountMinor;
        Currency = pricePaid.Currency;
        PurchasedAt = purchasedAt;
        ExpiresAt = expiresAt;
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>Set once the purchase payment is confirmed by webhook, not at checkout.</summary>
    public Guid? PaymentId { get; private set; }

    public long CallsPurchased { get; private set; }

    public long CallsRemaining { get; private set; }

    public long PricePaidMinor { get; private set; }

    public string Currency { get; private set; }

    public DateTimeOffset PurchasedAt { get; private set; }

    /// <summary>Null means the credits never expire.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    public Money PricePaid => new(PricePaidMinor, Currency);

    public bool IsDepleted => CallsRemaining <= 0;

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } expiry && now >= expiry;

    /// <summary>Usable right now: has balance left and has not expired.</summary>
    public bool IsUsableAt(DateTimeOffset now) => !IsDepleted && !IsExpiredAt(now);

    public void LinkPayment(Guid paymentId) => PaymentId = paymentId;

    // TODO(nisar): implement Consume (the body; the signature is below).
    //
    // Take up to `calls` from this pack and return how many were actually taken, so the
    // caller can carry the remainder to the next pack. Returning the consumed count
    // rather than void is what makes spending across several packs composable.
    //
    // Hint: the arithmetic is Math.Min. Two things are worth thinking about.
    //
    // First, why `now` is a parameter at all, when the method could just read
    // DateTimeOffset.UtcNow and check IsExpiredAt itself. Phase 4 runs this logic under a
    // Stripe Test Clock, where the time the business is operating in is months away from
    // the wall clock. A method that reads the ambient clock cannot be fast-forwarded, so
    // it cannot be tested, so the expiry branch never gets exercised until a real
    // customer hits it. Injecting time is not ceremony here; it is the only way this
    // branch is ever reachable in a test.
    //
    // Second, and this one is yours to decide: what should happen when the pack IS
    // expired? Returning 0 is lenient and composes (the caller moves to the next pack).
    // Throwing is strict and catches a caller who forgot to filter. Pick one, and write
    // down which kind of mistake you are optimising against — a silent 0 hides a bug in
    // the caller's filtering, while a throw puts a crash in a quota check that runs on
    // every single API call.
    //
    // (CreditPackTests covers the partial-consumption and expiry cases; the tests are
    // marked Skip until this works.)
    public long Consume(long calls, DateTimeOffset now)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");
}
