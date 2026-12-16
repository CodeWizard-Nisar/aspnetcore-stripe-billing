using Meterly.Core.Common;

namespace Meterly.Tests.Domain;

public class BillingPeriodTests
{
    private static readonly DateTimeOffset Jan1 = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb1 = new(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Start_is_inclusive_and_end_is_exclusive()
    {
        var january = new BillingPeriod(Jan1, Feb1);

        Assert.True(january.Contains(Jan1));

        // THE test that matters. A call at exactly the boundary instant belongs to
        // February, not to both months. With an inclusive end it would be billed twice —
        // and because Stripe's period boundaries land on whole seconds, that is not a
        // theoretical edge case, it is every customer whose cycle rolls over while they
        // are making requests.
        Assert.False(january.Contains(Feb1));
    }

    [Fact]
    public void Adjacent_periods_do_not_overlap()
    {
        var january = new BillingPeriod(Jan1, Feb1);
        var february = new BillingPeriod(Feb1, new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.False(january.Contains(Feb1));
        Assert.True(february.Contains(Feb1));
    }

    [Fact]
    public void Rejects_an_end_at_or_before_the_start()
    {
        // Makes the swapped-argument bug unrepresentable rather than merely unlikely.
        Assert.Throws<ArgumentException>(() => new BillingPeriod(Feb1, Jan1));
        Assert.Throws<ArgumentException>(() => new BillingPeriod(Jan1, Jan1));
    }
}
