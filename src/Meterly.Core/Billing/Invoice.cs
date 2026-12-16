using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Billing;

/// <summary>
/// A local replica of a provider invoice, plus the payments we have seen against it.
/// </summary>
public class Invoice : Entity, IExternallySynced
{
    private readonly List<Payment> _payments = [];

    private Invoice()
    {
        StripeInvoiceId = string.Empty;
        Currency = "USD";
    }

    public Invoice(
        Customer customer,
        string stripeInvoiceId,
        InvoiceStatus status,
        Money total,
        Money amountPaid)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentException.ThrowIfNullOrWhiteSpace(stripeInvoiceId);

        CustomerId = customer.Id;
        Customer = customer;
        StripeInvoiceId = stripeInvoiceId;
        Status = status;
        Currency = total.Currency;
        TotalMinor = total.AmountMinor;
        AmountPaidMinor = amountPaid.AmountMinor;
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>Provider id, e.g. "in_1QxYz...". Unique.</summary>
    public string StripeInvoiceId { get; private set; }

    /// <summary>
    /// The provider's human-facing number, e.g. "B1C2D3E4-0001". Nullable because draft
    /// invoices do not have one until they are finalised.
    /// </summary>
    public string? Number { get; private set; }

    /// <summary>Set when this invoice bills a subscription; null for one-off purchases.</summary>
    public Guid? SubscriptionId { get; private set; }

    public InvoiceStatus Status { get; private set; }

    public string Currency { get; private set; }

    /// <summary>Amount before tax and discounts.</summary>
    public long SubtotalMinor { get; private set; }

    public long TaxMinor { get; private set; }

    /// <summary>What the customer owes in total.</summary>
    public long TotalMinor { get; private set; }

    public long AmountPaidMinor { get; private set; }

    /// <summary>
    /// How much has been refunded against this invoice.
    /// </summary>
    /// <remarks>
    /// WHY refunds are tracked as an amount here and not only as separate Payment rows:
    /// Phase 4 supports partial refunds, and "is this invoice settled?" must account for
    /// them. Keeping a denormalised total on the invoice means the admin ledger view
    /// does not have to sum a child collection to answer the question the whole page is
    /// about — and gives reconciliation (Phase 5) a single scalar to compare with
    /// Stripe's own `amount_refunded`, which is how you detect a refund that happened in
    /// the Stripe dashboard and never reached us.
    /// </remarks>
    public long AmountRefundedMinor { get; private set; }

    /// <summary>The period this invoice bills for.</summary>
    public DateTimeOffset? PeriodStart { get; private set; }

    public DateTimeOffset? PeriodEnd { get; private set; }

    public DateTimeOffset? DueAt { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    /// <summary>
    /// Stripe-hosted URLs for the invoice page and PDF.
    /// </summary>
    /// <remarks>
    /// WHY we store links rather than rendering invoices ourselves: a compliant invoice
    /// carries tax identifiers, addresses and sequential numbering that vary by
    /// jurisdiction. Stripe already generates that correctly. Rendering your own is a
    /// surprisingly large project with legal consequences for getting it wrong.
    /// </remarks>
    public string? HostedInvoiceUrl { get; private set; }

    public string? InvoicePdfUrl { get; private set; }

    /// <summary>
    /// How many times the provider has tried to collect. Drives the dunning ladder in
    /// Phase 4 — attempt 1 is a nudge, attempt 4 is a final notice.
    /// </summary>
    public int AttemptCount { get; private set; }

    public IReadOnlyCollection<Payment> Payments => _payments.AsReadOnly();

    public Money Total => new(TotalMinor, Currency);

    public Money AmountPaid => new(AmountPaidMinor, Currency);

    public Money AmountRefunded => new(AmountRefundedMinor, Currency);

    /// <summary>What is still owed, floored at zero.</summary>
    public Money AmountRemaining => new(Math.Max(0, TotalMinor - AmountPaidMinor), Currency);

    // --- IExternallySynced -------------------------------------------------------

    public DateTimeOffset? LastSyncedEventAt { get; private set; }

    public string? LastSyncedEventId { get; private set; }

    public bool ShouldApply(DateTimeOffset eventCreatedAt)
        => LastSyncedEventAt is not { } applied || eventCreatedAt >= applied;

    public void MarkSynced(string eventId, DateTimeOffset eventCreatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);

        LastSyncedEventId = eventId;
        LastSyncedEventAt = eventCreatedAt;
    }

    // --- state -------------------------------------------------------------------

    public void ApplyProviderSnapshot(
        InvoiceStatus status,
        string? number,
        long subtotalMinor,
        long taxMinor,
        long totalMinor,
        long amountPaidMinor,
        long amountRefundedMinor,
        DateTimeOffset? periodStart,
        DateTimeOffset? periodEnd,
        DateTimeOffset? dueAt,
        DateTimeOffset? paidAt,
        string? hostedInvoiceUrl,
        string? invoicePdfUrl,
        int attemptCount)
    {
        Status = status;
        Number = number;
        SubtotalMinor = subtotalMinor;
        TaxMinor = taxMinor;
        TotalMinor = totalMinor;
        AmountPaidMinor = amountPaidMinor;
        AmountRefundedMinor = amountRefundedMinor;
        PeriodStart = periodStart;
        PeriodEnd = periodEnd;
        DueAt = dueAt;
        PaidAt = paidAt;
        HostedInvoiceUrl = hostedInvoiceUrl;
        InvoicePdfUrl = invoicePdfUrl;
        AttemptCount = attemptCount;
    }

    public void LinkSubscription(Guid subscriptionId) => SubscriptionId = subscriptionId;

    internal void AddPayment(Payment payment) => _payments.Add(payment);
}
