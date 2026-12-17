namespace Meterly.Billing.Checkout;

/// <summary>
/// Whether a failed call to the payment provider is worth trying again.
/// </summary>
/// <remarks>
/// WHY this distinction gets its own type rather than being inferred from a status code at
/// the call site: "retry or not" is the only question the web layer needs answered, and it
/// is a question about Stripe's semantics, not HTTP's. Deciding it here means the rule
/// lives next to the knowledge it depends on, and the endpoint cannot get it subtly wrong
/// by treating, say, a 402 as retryable because 4xx felt client-ish.
/// </remarks>
public enum CheckoutFailureKind
{
    /// <summary>
    /// The request may well succeed if repeated: a dropped connection, a 5xx, a 429.
    /// </summary>
    /// <remarks>
    /// Crucially, this also means WE DO NOT KNOW whether the session was created. A
    /// response lost on the way back is indistinguishable from a request that never
    /// arrived. The attempt row and its idempotency key are what make that answerable
    /// later.
    /// </remarks>
    Transient = 1,

    /// <summary>
    /// Stripe actively rejected the request and will reject it identically next time:
    /// a malformed request, a revoked key, a price that does not exist.
    /// </summary>
    /// <remarks>
    /// Note that this is OUR fault, never the customer's — their input was validated
    /// against the catalogue long before this point. A permanent failure is a deployment
    /// or configuration bug and should be loud.
    /// </remarks>
    Permanent = 2,
}

/// <summary>
/// A failure from the payment provider, already classified, with no provider types on it.
/// </summary>
/// <remarks>
/// WHY the endpoint catches this instead of <c>StripeException</c>: catching the SDK's
/// exception in Meterly.Web would put Stripe types back in the web layer, which is exactly
/// what <see cref="ICheckoutSessionGateway"/> exists to prevent. Translating at the
/// adapter keeps the whole of the SDK behind one boundary — and means swapping providers
/// changes one file rather than every catch block.
/// </remarks>
public sealed class CheckoutGatewayException : Exception
{
    public CheckoutGatewayException(
        CheckoutFailureKind kind,
        string reason,
        Exception? innerException = null)
        : base(reason, innerException)
    {
        Kind = kind;
        Reason = reason;
    }

    public CheckoutFailureKind Kind { get; }

    /// <summary>
    /// A short description of what went wrong, written for the CheckoutAttempt row rather
    /// than for the customer. Safe to persist: see StripeFailureClassifier for what is
    /// deliberately left out of it.
    /// </summary>
    public string Reason { get; }

    public bool IsTransient => Kind == CheckoutFailureKind.Transient;
}
