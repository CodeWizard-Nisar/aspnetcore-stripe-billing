using System.Diagnostics.CodeAnalysis;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Why a delivery was accepted or rejected at the door.
/// </summary>
/// <remarks>
/// Four ways to fail rather than one boolean, because they map to three DIFFERENT HTTP
/// status codes and two different owners. <see cref="NotConfigured"/> is our fault and must
/// make Stripe retry. <see cref="MissingSignature"/> and <see cref="InvalidSignature"/> are
/// the caller's fault and must not pretend to have succeeded.
/// <see cref="MalformedPayload"/> is a signature-valid body we cannot read, which should be
/// impossible and is therefore the one worth alerting on.
///
/// Collapsing these into "return 400 if anything is wrong" is the common version, and it is
/// how a rotated signing secret turns into three days of silently discarded billing events:
/// every real event gets a 400, Stripe exhausts its retries, and the only evidence is a
/// delivery-failure email to whoever owns the Stripe account.
/// </remarks>
public enum WebhookVerificationOutcome
{
    /// <summary>The signature matched and the envelope could be read.</summary>
    Verified = 1,

    /// <summary>No signing secret in this environment. We cannot judge authenticity.</summary>
    NotConfigured = 2,

    /// <summary>No Stripe-Signature header at all. Not a Stripe delivery.</summary>
    MissingSignature = 3,

    /// <summary>Header present, but the HMAC or the timestamp did not check out.</summary>
    InvalidSignature = 4,

    /// <summary>Signature valid, but the body is not an event envelope we can read.</summary>
    MalformedPayload = 5,
}

/// <summary>
/// The handful of fields the inbox needs, lifted out of a verified payload.
/// </summary>
/// <remarks>
/// LOOK AT WHAT IS NOT HERE: the event's <c>data.object</c>. Nothing about the thing the
/// event describes — no subscription, no invoice, no customer.
///
/// That omission is the single most important design decision in this file, so it is worth
/// being explicit about. The obvious implementation is Stripe.net's
/// <c>EventUtility.ConstructEvent</c>, which verifies the signature AND deserialises the
/// whole event into the SDK's typed model in one call. It is what every tutorial uses. The
/// problem is that it couples "is this delivery authentic?" to "does my SDK version
/// understand this payload?", and those questions fail at different times for different
/// reasons.
///
/// Stripe renders each event under the API version configured on the endpoint, which can
/// drift from the version your SDK compiles against. When they diverge — a field changes
/// type, an enum gains a member, an object is restructured — the typed deserialisation
/// throws. If that happens inside the HTTP endpoint, the event is never stored, Stripe gets
/// a 500, Stripe retries, the retry hits the same deserialisation, and the loop continues
/// until the endpoint is disabled. You have lost the event, and you have lost it in the one
/// way that is hardest to recover from: there is no row to look at.
///
/// Reading five primitive fields with System.Text.Json cannot fail for any of those
/// reasons. The full payload is stored verbatim and typed deserialisation happens later, in
/// the processor, where a failure costs a retryable row rather than a lost event. The
/// endpoint's job is to decide whether the message is AUTHENTIC. Deciding whether it is
/// INTELLIGIBLE is somebody else's job, later, where getting it wrong is cheap.
/// </remarks>
public sealed record VerifiedWebhookEnvelope(
    string EventId,
    string EventType,
    DateTimeOffset EventCreatedAt,
    string? ApiVersion,
    bool IsLiveMode);

/// <summary>The outcome of checking one delivery at the door.</summary>
public sealed class WebhookVerificationResult
{
    private WebhookVerificationResult(
        WebhookVerificationOutcome outcome,
        VerifiedWebhookEnvelope? envelope,
        string reason)
    {
        Outcome = outcome;
        Envelope = envelope;
        Reason = reason;
    }

    public WebhookVerificationOutcome Outcome { get; }

    public VerifiedWebhookEnvelope? Envelope { get; }

    /// <summary>
    /// A short, log-safe explanation.
    /// </summary>
    /// <remarks>
    /// Log-safe is the operative word, and it is why this is a field we write rather than
    /// the exception message we were handed. Stripe.net's signature failures are unusually
    /// helpful — recent versions report the length and last four characters of the secret
    /// you supplied, and a hash of the body — which is exactly what you want in a developer's
    /// terminal and exactly what you do not want pasted into a shared log aggregator by a
    /// catch-all handler. We keep our own one-line reason and log the exception separately,
    /// at a level we choose.
    /// </remarks>
    public string Reason { get; }

    [MemberNotNullWhen(true, nameof(Envelope))]
    public bool IsVerified => Outcome == WebhookVerificationOutcome.Verified;

    public static WebhookVerificationResult Verified(VerifiedWebhookEnvelope envelope) =>
        new(WebhookVerificationOutcome.Verified, envelope, "Signature verified.");

    public static WebhookVerificationResult Rejected(
        WebhookVerificationOutcome outcome,
        string reason) =>
        new(outcome, envelope: null, reason);
}

/// <summary>
/// Decides whether a request body really came from Stripe.
/// </summary>
/// <remarks>
/// An interface rather than a static call for two reasons, only one of which is testing.
///
/// The other is that "no signing secret configured" needs a real implementation rather than
/// a null check scattered through the endpoint — see
/// <see cref="UnconfiguredWebhookSignatureVerifier"/>. Making the unconfigured case a type
/// means the endpoint has exactly one code path and cannot forget the guard, which is the
/// same reasoning behind UnconfiguredCheckoutSessionGateway in Phase 2.
/// </remarks>
public interface IWebhookSignatureVerifier
{
    /// <param name="payload">
    /// The request body, decoded from the exact bytes received. See
    /// <see cref="StripeWebhookSignatureVerifier"/> for why "exact" is load-bearing.
    /// </param>
    /// <param name="signatureHeader">The Stripe-Signature header value, or null if absent.</param>
    WebhookVerificationResult Verify(string payload, string? signatureHeader);
}
