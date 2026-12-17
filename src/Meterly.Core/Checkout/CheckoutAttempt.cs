using Meterly.Core.Common;
using Meterly.Core.Customers;

namespace Meterly.Core.Checkout;

/// <summary>
/// A record of one attempt to buy something, written BEFORE Stripe is called.
/// </summary>
/// <remarks>
/// WHY this row exists at all, when Stripe already records every Checkout Session:
/// because the window between "we decided to call Stripe" and "we received Stripe's
/// answer" is the one place in this system where state can exist at Stripe and nowhere
/// else. If the process is killed, the pod is recycled, or the HTTP response is simply
/// lost on the way back, Stripe has a live Checkout Session and we have no idea it
/// exists. A customer can then complete a purchase we have no record of asking for, and
/// the first we hear of it is a webhook referencing a session id we cannot explain.
///
/// Writing the row first turns that unknown into a known. An attempt stuck at
/// <see cref="CheckoutAttemptStatus.Pending"/> with no session id is exactly the evidence
/// that something was lost mid-call, and the reconciliation job in Phase 5 can go and ask
/// Stripe what actually happened. This is the write-ahead log idea applied to a network
/// call: record the intent, perform the action, record the outcome. Databases do it for
/// the same reason, and so does every system that has to survive being interrupted at the
/// worst possible moment.
///
/// WHY the price id is copied onto the row rather than looked up later from the
/// catalogue: the catalogue is configuration, and configuration changes. When a webhook
/// arrives three days from now carrying a price id, "which plan was this?" must be
/// answerable from what we actually sent, not from what the config file says today. A
/// snapshot of a decision is evidence; a re-derivation of it is a guess.
/// </remarks>
public class CheckoutAttempt : Entity
{
    private CheckoutAttempt()
    {
        PlanKey = string.Empty;
        StripePriceId = string.Empty;
    }

    public CheckoutAttempt(Customer customer, string planKey, string stripePriceId)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentException.ThrowIfNullOrWhiteSpace(planKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(stripePriceId);

        CustomerId = customer.Id;
        Customer = customer;
        PlanKey = planKey;
        StripePriceId = stripePriceId;
        Status = CheckoutAttemptStatus.Pending;
    }

    public Guid CustomerId { get; private set; }

    public Customer Customer { get; private set; } = null!;

    /// <summary>The catalogue key the customer asked for, e.g. "pro-monthly".</summary>
    public string PlanKey { get; private set; }

    /// <summary>The price id we are about to send, snapshotted. See the class remarks.</summary>
    public string StripePriceId { get; private set; }

    public CheckoutAttemptStatus Status { get; private set; }

    /// <summary>
    /// Stripe's <c>cs_test_...</c> id, once we have it. Null while Pending — and null on a
    /// row that is stuck, which is the whole diagnostic value of this column.
    /// </summary>
    public string? StripeCheckoutSessionId { get; private set; }

    public DateTimeOffset? SessionCreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>
    /// When we gave up on this attempt. Separate from <see cref="Entity.UpdatedAt"/>
    /// because UpdatedAt moves on every subsequent write, and the admin timeline needs
    /// the moment the failure happened, not the moment the row was last touched.
    /// </summary>
    public DateTimeOffset? FailedAt { get; private set; }

    /// <summary>
    /// Why this attempt failed, in our words. Deliberately not the raw provider payload:
    /// Stripe error messages are written for developers and sometimes echo back request
    /// contents, which is not something to store unexamined on a customer-linked row.
    /// </summary>
    public string? FailureReason { get; private set; }

    /// <summary>
    /// The idempotency key sent to Stripe when creating the session.
    /// </summary>
    /// <remarks>
    /// WHY it is derived from <see cref="Entity.Id"/> rather than generated at call time:
    /// an idempotency key is only worth anything if a RETRY presents the SAME key. A key
    /// generated just before the HTTP call is new on every attempt, so a retry after a
    /// timeout creates a second Checkout Session — the precise duplicate the mechanism
    /// exists to prevent. Deriving it from a row written before the first call means the
    /// key survives a crash, a restart and a redeploy, because it is stored.
    ///
    /// This is also why <see cref="Entity"/> uses a client-generated GUID: an identity int
    /// is not knowable until after INSERT, and the key has to exist before the call.
    /// </remarks>
    public string IdempotencyKey => $"checkout:{Id}";

    /// <summary>True once nothing further can happen to this attempt.</summary>
    public bool IsTerminal => Status
        is CheckoutAttemptStatus.Completed
        or CheckoutAttemptStatus.Failed
        or CheckoutAttemptStatus.Expired;

    /// <summary>
    /// Marks the attempt completed. Called from the Phase 3 webhook handler, never from
    /// the browser returning to the success page — see the success page for why.
    /// </summary>
    public void MarkCompleted(DateTimeOffset now)
    {
        Status = CheckoutAttemptStatus.Completed;
        CompletedAt = now;
    }

    /// <summary>Marks the attempt expired, from Stripe's checkout.session.expired event.</summary>
    public void MarkExpired() => Status = CheckoutAttemptStatus.Expired;

    /// <summary>
    /// Records that Stripe returned a Checkout Session for this attempt.
    /// </summary>
    /// <remarks>
    /// The assignments are trivial. The guards are the method, and the order they are
    /// checked in is itself a decision — so, in order:
    ///
    /// 1. The SAME session id arriving twice is not an error, it is the expected shape of
    ///    a successful retry. When our first request to Stripe times out, the retry
    ///    carries the same idempotency key, so Stripe replays the original response and we
    ///    are handed the same session id a second time. Throwing here would mean the retry
    ///    path fails precisely when it worked. It is a no-op in every status, including
    ///    terminal ones, because repeating a fact that is already recorded cannot be wrong.
    ///
    /// 2. A DIFFERENT session id is checked next, and before the terminal check, because
    ///    it is the more alarming of the two failures: two live sessions exist at Stripe
    ///    for one attempt, either of which can still charge a card, and the idempotency key
    ///    that was supposed to prevent that did not. Overwriting would discard the only
    ///    handle we have on the first one. Both ids go in the message because the whole
    ///    point of the exception is to let somebody go and look at both sessions.
    ///
    /// 3. A session arriving for a TERMINAL attempt is the "slow 500" case: our call
    ///    appeared to fail, we marked it Failed, and Stripe had actually succeeded all
    ///    along. Refusing it keeps the two facts in conflict and visible rather than
    ///    quietly reopening something a human has already acted on.
    /// </remarks>
    public void MarkSessionCreated(string sessionId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (string.Equals(StripeCheckoutSessionId, sessionId, StringComparison.Ordinal))
        {
            // Deliberately does NOT move SessionCreatedAt. The first call is when the
            // session actually came into existence at Stripe; a retry is just us finding
            // out about it again, and overwriting the timestamp would quietly extend the
            // window IsAbandonedAt measures.
            return;
        }

        if (StripeCheckoutSessionId is { } existing)
        {
            throw new InvalidOperationException(
                $"Checkout attempt {Id} already has Stripe session '{existing}' and was " +
                $"handed a different one, '{sessionId}'. Two sessions exist for one " +
                "attempt, so the idempotency key did not hold. Both may still be payable " +
                "— inspect them at Stripe before expiring either.");
        }

        if (IsTerminal)
        {
            throw new InvalidOperationException(
                $"Checkout attempt {Id} is already {Status} and cannot accept Stripe " +
                $"session '{sessionId}'. This usually means our request appeared to fail " +
                "and in fact succeeded; the session is live and unrecorded.");
        }

        StripeCheckoutSessionId = sessionId;
        SessionCreatedAt = now;
        Status = CheckoutAttemptStatus.SessionCreated;
    }

    /// <summary>
    /// Records that this attempt failed, and why.
    /// </summary>
    /// <remarks>
    /// Two decisions worth stating, because both look like nitpicks and are not.
    ///
    /// The reason is truncated rather than allowed to overflow. FailureReason is a bounded
    /// column, and provider error text is not bounded. An over-long string throws at
    /// SaveChanges — and the save that throws is the one recording that something has
    /// already gone wrong, so the failure to store the evidence happens at the exact moment
    /// the evidence matters. Truncating in the domain keeps that rule next to the rule it
    /// protects, instead of in whichever caller remembers.
    ///
    /// A COMPLETED attempt is not moved to Failed. This ordering is not hypothetical: the
    /// webhook saying the session completed can arrive while our own HTTP call is still
    /// timing out, so Completed-then-Fail is a real sequence rather than a caller bug. The
    /// state we want to be looking at during a refund conversation is the one that says the
    /// customer paid — "Failed" on a row where money moved would send support down entirely
    /// the wrong path. The reason is still recorded, so the row reads as "this completed,
    /// and here is the error our own call hit", which is exactly the truth.
    ///
    /// For the same reason an existing reason is never overwritten: the first failure is
    /// the cause and everything after it is a consequence.
    /// </remarks>
    public void Fail(string reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        // ??= throughout: first reason wins.
        FailureReason ??= Truncate(reason);

        if (IsTerminal)
        {
            return;
        }

        Status = CheckoutAttemptStatus.Failed;
        FailedAt = now;
    }

    // Our own failure messages are short because we write them; the long things are
    // provider payloads and stack traces, which this column deliberately does not store
    // (see FailureReason). 500 characters is therefore generous for the intended content
    // and a backstop for the rest. The cut is silent, matching WebhookEvent.LastError.
    private static string Truncate(string value) =>
        value.Length <= 500 ? value : value[..500];

    // TODO(nisar): implement IsAbandonedAt (the body; the signature is below).
    //
    // True when this attempt was started, never finished, and enough time has passed that
    // it never will be.
    //
    // Hint: abandonment is the one outcome Stripe never tells us about, because "customer
    // closed the tab" generates no event. It therefore cannot be a status — it has to be
    // computed from elapsed time against a non-terminal attempt.
    //
    // The question worth sitting with is WHICH timestamp you measure from, and it differs
    // per status. A Pending row never reached Stripe, so measure from CreatedAt and the
    // window is short — seconds, because that is an in-flight HTTP call, and anything
    // older is a lost response worth investigating. A SessionCreated row is a customer
    // sitting on Stripe's payment form, so measure from SessionCreatedAt and the window is
    // Stripe's own session lifetime (24 hours by default). Using one window for both
    // either flags live customers as abandoned or lets lost calls sit unnoticed for a day.
    //
    // (CheckoutAttemptTests covers both branches and the terminal case.)
    public bool IsAbandonedAt(DateTimeOffset now, TimeSpan pendingWindow, TimeSpan sessionWindow)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");
}
