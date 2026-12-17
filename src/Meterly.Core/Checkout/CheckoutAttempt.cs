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

    // TODO(nisar): implement MarkSessionCreated (the body; the signature is below).
    //
    // Record that Stripe returned a Checkout Session: store the id, stamp
    // SessionCreatedAt, and move Status to SessionCreated.
    //
    // Hint: the assignments are the easy part. The decisions are the guards.
    //
    // 1. Which statuses may this be called from? Pending is obviously fine. What about
    //    being called twice with the SAME session id — is that an error, or the expected
    //    shape of a retry that succeeded on the second attempt after the first response
    //    was lost? (Think about what the caller in step 4 will actually do.)
    //
    // 2. Being called twice with DIFFERENT session ids is a different thing entirely: it
    //    means two sessions exist at Stripe for one attempt, so our idempotency key did
    //    not do its job. Silently overwriting loses the first session id, and that id is
    //    the only handle we have on a live session that can still take money. Decide
    //    whether that is a throw, and if so, what the message needs to contain to be
    //    useful at 3am.
    //
    // 3. Should this be callable on a terminal attempt — a session arriving for something
    //    already marked Failed? That is the "slow 500" case: we gave up, Stripe had
    //    actually succeeded. IsTerminal is there for you.
    //
    // (CheckoutAttemptTests covers these; the tests are marked Skip until this works.)
    public void MarkSessionCreated(string sessionId, DateTimeOffset now)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

    // TODO(nisar): implement Fail (the body; the signature is below).
    //
    // Move the attempt to Failed and record why.
    //
    // Hint: two things that look like nitpicks and are not.
    //
    // First, FailureReason is a bounded column (500 characters, see the EF configuration).
    // Provider exception messages are not bounded, and a stack trace or a serialised error
    // body will exceed it. An unbounded string going into a bounded column throws at
    // SaveChanges — and the save that throws is the one recording that something already
    // went wrong, so you lose the evidence at the exact moment you need it. Truncate here,
    // in the domain, where the rule lives. (WebhookEvent.LastError does the same thing;
    // look at how it handles the length.)
    //
    // Second: should failing an already-Completed attempt be allowed? Consider the
    // ordering you cannot control — a webhook saying "completed" can arrive while our own
    // HTTP call is still timing out, so Completed-then-Fail is a real sequence, not a bug
    // in the caller. Whichever way you decide, the question to answer in a comment is
    // "which state do we want to be looking at during the refund conversation".
    //
    // (CheckoutAttemptTests covers truncation and the terminal-state rules.)
    public void Fail(string reason, DateTimeOffset now)
        => throw new NotImplementedException("TODO(nisar): see the hint above.");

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
