using Microsoft.Extensions.Logging;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Registered in place of the real verifier when no signing secret is configured.
/// </summary>
/// <remarks>
/// WHY THIS TYPE EXISTS AT ALL, rather than an `if (secret is null)` in the endpoint: the
/// null check is the thing that gets deleted. Someone refactors the endpoint, moves the
/// guard below the point where the payload is read, or adds a second entry point that
/// forgets it — and the result is an application that processes unverified webhooks, which
/// is a free-subscription vulnerability with no error message. Expressing the unconfigured
/// state as an implementation means there is no branch to delete: the endpoint has one code
/// path, and the composition root is the only place that decides which verifier it talks to.
/// Same reasoning as Phase 2's UnconfiguredCheckoutSessionGateway.
///
/// WHY IT REJECTS RATHER THAN THROWS, which is the opposite of the checkout gateway's
/// choice: the two are answering different questions. Checkout is a human clicking a button,
/// so an exception becomes a 500 somebody notices immediately. A webhook has no human, and
/// what matters is Stripe's reaction to the status code. We want the retry — 503, for up to
/// three days — so that the events are still queued at Stripe when the secret is restored.
/// Throwing would also produce a 5xx and a retry, but it buries a configuration problem in a
/// stack trace instead of saying what is missing.
///
/// This path is reachable on a freshly cloned repository with no Stripe keys at all. It is
/// NOT reachable with a secret key but no signing secret, because StripeOptions.Validate
/// refuses to start in that state — a deliberate asymmetry: a half-configured billing
/// integration should fail loudly at boot, an unconfigured one should still let a reader run
/// the app and look around.
/// </remarks>
public sealed class UnconfiguredWebhookSignatureVerifier(
    ILogger<UnconfiguredWebhookSignatureVerifier> logger) : IWebhookSignatureVerifier
{
    public WebhookVerificationResult Verify(string payload, string? signatureHeader)
    {
        // Critical, because this is a delivery we are refusing to accept. Every one of these
        // is an event sitting in Stripe's retry queue with a countdown on it, and the
        // countdown ends with the endpoint disabled and billing state frozen wherever it
        // happened to be.
        logger.LogCritical(
            "A webhook delivery arrived but Stripe:WebhookSigningSecret is not configured, " +
            "so its authenticity cannot be checked and it will NOT be processed. Returning " +
            "503 so Stripe retries. Fix it with: dotnet user-secrets set " +
            "\"Stripe:WebhookSigningSecret\" \"whsec_...\" --project src/Meterly.Web");

        return WebhookVerificationResult.Rejected(
            WebhookVerificationOutcome.NotConfigured,
            "No webhook signing secret is configured in this environment.");
    }
}
