using Meterly.Core.Common;

namespace Meterly.Tests.Domain;

public class MoneyTests
{
    [Fact]
    public void Currency_is_normalised_to_uppercase()
    {
        // Stripe reports "usd"; humans write "USD". Both must compare equal, and since
        // Money is a record struct, equality is field-by-field — so normalisation has to
        // happen on construction or two equal amounts compare unequal.
        Assert.Equal(new Money(2900, "USD"), new Money(2900, "usd"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("US")]
    [InlineData("USDD")]
    public void Rejects_anything_that_is_not_an_iso_code(string currency)
    {
        Assert.ThrowsAny<ArgumentException>(() => new Money(100, currency));
    }

    [Fact]
    public void Negative_amounts_are_allowed()
    {
        // Deliberately permitted: refunds, credit notes and proration adjustments are
        // genuinely negative amounts, and a value object that forbids them forces every
        // caller to carry a separate sign flag — which is how a refund ends up applied
        // as a charge.
        var refund = Money.Usd(-2900);

        Assert.Equal(-2900, refund.AmountMinor);
    }

    // ===== The spec for TODO(nisar) in Money.Add / Money.Subtract =====
    // Remove the Skip once implemented.

    [Fact(Skip = "TODO(nisar): implement Money.Add.")]
    public void Add_sums_amounts_in_the_same_currency()
    {
        Assert.Equal(Money.Usd(4000), Money.Usd(2900) + Money.Usd(1100));
    }

    [Fact(Skip = "TODO(nisar): implement Money.Subtract.")]
    public void Subtract_can_produce_a_negative_result()
    {
        Assert.Equal(Money.Usd(-1000), Money.Usd(2900) - Money.Usd(3900));
    }

    [Fact(Skip = "TODO(nisar): implement Money.Add.")]
    public void Add_refuses_to_mix_currencies()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => Money.Usd(2900) + new Money(2900, "EUR"));

        // The message must name both currencies: an exception that says only
        // "currency mismatch" tells you nothing when it fires in a nightly job over
        // ten thousand invoices.
        Assert.Contains("USD", ex.Message, StringComparison.Ordinal);
        Assert.Contains("EUR", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = "TODO(nisar): decide how zero interacts with currency, then implement.")]
    public void Adding_zero_of_another_currency_is_your_design_decision()
    {
        // This test exists to force the decision rather than to assert a specific answer.
        // Make it express whatever you chose, and leave the reasoning in a comment.
        //
        // The case that matters:
        //   invoices.Aggregate(Money.ZeroIn("USD"), (sum, i) => sum + i.Total)
        // over a customer billed in EUR. Strict currency checking throws; lenient zero
        // handling returns the EUR total. Which is correct, and what does the other one
        // do to the reconciliation job?
        Assert.Fail("Replace with your chosen behaviour.");
    }
}
