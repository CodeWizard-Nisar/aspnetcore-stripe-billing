using Meterly.Core.Billing;
using Meterly.Core.Common;
using Meterly.Core.Subscriptions;

namespace Meterly.Core.Customers;

/// <summary>
/// A Meterly account. Owns at most one active subscription at a time.
/// </summary>
public class Customer : Entity
{
    private readonly List<Subscription> _subscriptions = [];
    private readonly List<CreditPack> _creditPacks = [];
    private readonly List<Invoice> _invoices = [];

    private Customer()
    {
        Email = string.Empty;
        DisplayName = string.Empty;
    }

    public Customer(string email, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        Email = email.Trim().ToLowerInvariant();
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? Email : displayName.Trim();
    }

    /// <summary>Lowercased on write so the unique index behaves predictably.</summary>
    public string Email { get; private set; }

    public string DisplayName { get; private set; }

    /// <summary>
    /// The provider's id for this customer, e.g. "cus_QxYz123". Null until the customer
    /// first reaches checkout — a Free-tier user never needs one.
    ///
    /// WHY storing this string does not violate the no-Stripe-in-Core rule: it is an
    /// opaque correlation token, not a Stripe SDK type. Core cannot do anything with it
    /// except hand it back to the billing layer. Compare with taking a dependency on
    /// Stripe.Customer, which would drag in HTTP clients, API versioning and
    /// ExpandableField&lt;T&gt; semantics.
    ///
    /// WHY it is nullable and NOT the primary key: Stripe is a downstream system we
    /// might one day replace, and more practically, customer creation in Stripe can
    /// fail while the signup must still succeed. A local identity that does not depend
    /// on an external call completing is what lets you retry that call later.
    /// </summary>
    public string? StripeCustomerId { get; private set; }

    /// <summary>
    /// Whether the account is allowed to call the API at all. Separate from subscription
    /// status: a Free user has no subscription but is enabled, and a fraud-blocked user
    /// may have a perfectly healthy subscription but be disabled.
    /// </summary>
    public bool IsApiEnabled { get; private set; } = true;

    public IReadOnlyCollection<Subscription> Subscriptions => _subscriptions.AsReadOnly();

    public IReadOnlyCollection<CreditPack> CreditPacks => _creditPacks.AsReadOnly();

    public IReadOnlyCollection<Invoice> Invoices => _invoices.AsReadOnly();

    /// <summary>
    /// Records the provider id once it exists.
    /// </summary>
    /// <remarks>
    /// WHY this refuses to overwrite a different id rather than just assigning: two
    /// concurrent checkout attempts can each create a Stripe customer, and whichever
    /// webhook lands second would otherwise silently repoint this account at the second
    /// customer — orphaning the subscription and payment methods attached to the first.
    /// Failing loudly here surfaces it as a reconciliation issue (Phase 5) instead of a
    /// customer who cannot see their own invoices. Phase 2 prevents the duplicate in
    /// the first place with a deterministic idempotency key.
    /// </remarks>
    public void LinkToProvider(string stripeCustomerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stripeCustomerId);

        if (StripeCustomerId is not null && StripeCustomerId != stripeCustomerId)
        {
            throw new InvalidOperationException(
                $"Customer {Id} is already linked to {StripeCustomerId}; refusing to relink to " +
                $"{stripeCustomerId}. This indicates a duplicate provider customer.");
        }

        StripeCustomerId = stripeCustomerId;
    }

    public void DisableApiAccess() => IsApiEnabled = false;

    public void EnableApiAccess() => IsApiEnabled = true;

    /// <summary>
    /// The subscription that governs billing right now, if any.
    /// </summary>
    /// <remarks>
    /// WHY "the one that is live" is not simply "the newest row": cancelled and expired
    /// subscriptions are kept forever for the admin timeline and for invoice history, so
    /// the table accumulates several rows per customer. A customer who cancels and
    /// resubscribes has two, and the newest is not always the live one when webhooks
    /// arrive out of order mid-switch.
    /// </remarks>
    public Subscription? ActiveSubscription =>
        _subscriptions
            .Where(s => s.Status.IsLive())
            .OrderByDescending(s => s.CurrentPeriodStart ?? s.CreatedAt)
            .FirstOrDefault();

    internal void AddSubscription(Subscription subscription) => _subscriptions.Add(subscription);

    internal void AddCreditPack(CreditPack pack) => _creditPacks.Add(pack);
}
