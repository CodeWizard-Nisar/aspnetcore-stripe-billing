using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Billing;

/// <summary>
/// One attempt to move money. Maps to a provider PaymentIntent.
/// </summary>
/// <remarks>
/// WHY failed attempts get a row rather than only successes: the failure detail is the
/// product. `card_declined` with decline code `insufficient_funds` should be retried in
/// three days; `do_not_honor` needs the customer to ring their bank; `expired_card`
/// needs a new card and nothing else will ever work. Phase 4's dunning ladder branches
/// on exactly this, and you cannot branch on a row you never wrote. It is also the only
/// way to answer "how many times did we try before they churned?" — a question that
/// turns out to matter a great deal when you are deciding how aggressive dunning
/// should be.
/// </remarks>
public class Payment : Entity, IExternallySynced
{
    private Payment()
    {
        StripePaymentIntentId = string.Empty;
        Currency = "USD";
    }

    public Payment(
        Customer customer,
        string stripePaymentIntentId,
        PaymentStatus status,
        Money amount)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentException.ThrowIfNullOrWhiteSpace(stripePaymentIntentId);

        CustomerId = customer.Id;
        Customer = customer;
        StripePaymentIntentId = stripePaymentIntentId;
        Status = status;
        AmountMinor = amount.AmountMinor;
        Currency = amount.Currency;
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>Null for one-off purchases that are not invoiced (credit packs).</summary>
    public Guid? InvoiceId { get; private set; }

    public Invoice? Invoice { get; private set; }

    /// <summary>Provider id, e.g. "pi_3QxYz...". Unique.</summary>
    public string StripePaymentIntentId { get; private set; }

    /// <summary>
    /// The charge id, e.g. "ch_3QxYz...". Nullable because a PaymentIntent that never
    /// got past `requires_action` has no charge.
    ///
    /// WHY both ids are kept: refunds are issued against a *charge*, while the
    /// authentication and failure story lives on the *intent*. Phase 4 needs both, and
    /// deriving one from the other requires an extra API call you will not want to make
    /// inside a webhook handler.
    /// </summary>
    public string? StripeChargeId { get; private set; }

    public PaymentStatus Status { get; private set; }

    public string Currency { get; private set; }

    public long AmountMinor { get; private set; }

    public long AmountRefundedMinor { get; private set; }

    /// <summary>Machine-readable failure code, e.g. "card_declined".</summary>
    public string? FailureCode { get; private set; }

    /// <summary>
    /// The issuer's decline code, e.g. "insufficient_funds". Distinct from
    /// <see cref="FailureCode"/>: Stripe's code says what kind of failure it was, the
    /// decline code says what the bank actually objected to. The retry decision depends
    /// on the latter.
    /// </summary>
    public string? DeclineCode { get; private set; }

    /// <summary>Human-readable message, safe to show the customer.</summary>
    public string? FailureMessage { get; private set; }

    /// <summary>Last four digits and brand, for "the card ending 4242 was declined".</summary>
    public string? CardBrand { get; private set; }

    public string? CardLast4 { get; private set; }

    public DateTimeOffset? SucceededAt { get; private set; }

    public DateTimeOffset? FailedAt { get; private set; }

    public Money Amount => new(AmountMinor, Currency);

    public Money AmountRefunded => new(AmountRefundedMinor, Currency);

    /// <summary>Amount kept after refunds — the figure the ledger must agree with Stripe on.</summary>
    public Money NetAmount => new(AmountMinor - AmountRefundedMinor, Currency);

    public bool IsFullyRefunded => AmountMinor > 0 && AmountRefundedMinor >= AmountMinor;

    public bool IsPartiallyRefunded => AmountRefundedMinor > 0 && AmountRefundedMinor < AmountMinor;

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
        PaymentStatus status,
        string? chargeId,
        long amountMinor,
        long amountRefundedMinor,
        string? failureCode,
        string? declineCode,
        string? failureMessage,
        string? cardBrand,
        string? cardLast4,
        DateTimeOffset? succeededAt,
        DateTimeOffset? failedAt)
    {
        Status = status;
        StripeChargeId = chargeId;
        AmountMinor = amountMinor;
        AmountRefundedMinor = amountRefundedMinor;
        FailureCode = failureCode;
        DeclineCode = declineCode;
        FailureMessage = failureMessage;
        CardBrand = cardBrand;
        CardLast4 = cardLast4;
        SucceededAt = succeededAt;
        FailedAt = failedAt;
    }

    public void AttachToInvoice(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        InvoiceId = invoice.Id;
        Invoice = invoice;
        invoice.AddPayment(this);
    }
}
