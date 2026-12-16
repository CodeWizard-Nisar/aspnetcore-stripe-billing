using Meterly.Core.Subscriptions;

namespace Meterly.Tests.Domain;

/// <summary>
/// Pins the commercial policy encoded in <see cref="SubscriptionStatusExtensions"/>.
/// </summary>
/// <remarks>
/// WHY these deserve tests despite being one-liners: they are the rules that decide
/// whether a paying customer can use the product. A refactor that "tidies" PastDue out of
/// the access list locks out every customer whose card momentarily failed, and nothing
/// else in the system would catch it.
/// </remarks>
public class SubscriptionAccessTests
{
    [Theory]
    [InlineData(SubscriptionStatus.Trialing)]
    [InlineData(SubscriptionStatus.Active)]
    [InlineData(SubscriptionStatus.PastDue)]
    public void Access_is_granted_while_recovery_is_still_possible(SubscriptionStatus status)
    {
        // PastDue is the interesting one. Stripe is still retrying the invoice; cutting
        // the customer off over an expired card, before those retries are exhausted, is a
        // self-inflicted churn event.
        Assert.True(status.GrantsProductAccess());
    }

    [Theory]
    [InlineData(SubscriptionStatus.Unpaid)]
    [InlineData(SubscriptionStatus.Canceled)]
    [InlineData(SubscriptionStatus.Incomplete)]
    [InlineData(SubscriptionStatus.IncompleteExpired)]
    [InlineData(SubscriptionStatus.Paused)]
    [InlineData(SubscriptionStatus.Pending)]
    public void Access_is_refused_once_it_is_not(SubscriptionStatus status)
    {
        // Unpaid means retries ARE exhausted — the signal has changed from "a payment
        // glitched" to "this is not getting paid".
        //
        // Incomplete is the abandoned-3DS case: checkout started, the bank asked for
        // authentication, the customer closed the tab. Nothing was ever paid.
        Assert.False(status.GrantsProductAccess());
    }

    [Fact]
    public void Live_is_broader_than_has_access()
    {
        // Unpaid and Paused subscriptions still EXIST for billing purposes (they appear
        // on the account page, they can be recovered, they hold a Stripe object) while
        // granting no access. Collapsing these two questions into one boolean is how a
        // customer ends up with no visible subscription to fix.
        Assert.True(SubscriptionStatus.Unpaid.IsLive());
        Assert.False(SubscriptionStatus.Unpaid.GrantsProductAccess());

        Assert.False(SubscriptionStatus.Canceled.IsLive());
        Assert.False(SubscriptionStatus.IncompleteExpired.IsLive());
    }
}
