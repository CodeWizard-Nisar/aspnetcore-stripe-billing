using Meterly.Core.Billing;
using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Tests.Domain;

public class CreditPackTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static CreditPack Pack(long calls = 100_000, DateTimeOffset? expiresAt = null) =>
        new(
            new Customer("dev@example.com", "Dev"),
            calls,
            Money.Usd(4_900),
            purchasedAt: Now.AddDays(-10),
            expiresAt: expiresAt);

    [Fact]
    public void A_new_pack_starts_with_its_full_balance()
    {
        var pack = Pack();

        Assert.Equal(100_000, pack.CallsPurchased);
        Assert.Equal(100_000, pack.CallsRemaining);
        Assert.False(pack.IsDepleted);
        Assert.True(pack.IsUsableAt(Now));
    }

    [Fact]
    public void A_pack_with_no_expiry_is_usable_indefinitely()
    {
        var pack = Pack(expiresAt: null);

        Assert.True(pack.IsUsableAt(Now.AddYears(5)));
    }

    [Fact]
    public void Expiry_is_inclusive_of_the_instant_it_expires()
    {
        var expiry = Now.AddDays(1);
        var pack = Pack(expiresAt: expiry);

        Assert.True(pack.IsUsableAt(expiry.AddTicks(-1)));
        Assert.False(pack.IsUsableAt(expiry));
    }

    [Fact]
    public void Rejects_a_pack_with_no_calls()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Pack(calls: 0));
    }

    // ===== The spec for TODO(nisar) in CreditPack.Consume =====

    [Fact(Skip = "TODO(nisar): implement CreditPack.Consume.")]
    public void Consume_takes_what_it_can_and_reports_how_much()
    {
        var pack = Pack(calls: 1_000);

        var taken = pack.Consume(400, Now);

        Assert.Equal(400, taken);
        Assert.Equal(600, pack.CallsRemaining);
    }

    [Fact(Skip = "TODO(nisar): implement CreditPack.Consume.")]
    public void Consume_never_takes_more_than_the_balance()
    {
        // THE reason the method returns a count instead of void: the caller needs to know
        // there are 500 calls still to find elsewhere. Without the return value, spending
        // across several packs cannot be written correctly.
        var pack = Pack(calls: 1_000);

        var taken = pack.Consume(1_500, Now);

        Assert.Equal(1_000, taken);
        Assert.Equal(0, pack.CallsRemaining);
        Assert.True(pack.IsDepleted);
    }

    [Fact(Skip = "TODO(nisar): implement CreditPack.Consume, then assert YOUR expiry decision.")]
    public void Consuming_an_expired_pack_does_what_you_decided_it_should()
    {
        var pack = Pack(calls: 1_000, expiresAt: Now.AddDays(-1));

        // Two defensible behaviours — assert the one you chose and delete the other:
        //
        //   Assert.Equal(0, pack.Consume(100, Now));            // lenient: composes
        //   Assert.Throws<InvalidOperationException>(() => ...); // strict: catches callers
        //
        // Whichever you pick, CallsRemaining must be unchanged.
        Assert.Fail("Assert your chosen expired-pack behaviour.");
        Assert.Equal(1_000, pack.CallsRemaining);
    }
}
