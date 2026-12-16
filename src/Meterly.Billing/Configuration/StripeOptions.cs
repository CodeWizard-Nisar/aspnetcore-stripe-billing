using System.ComponentModel.DataAnnotations;

namespace Meterly.Billing.Configuration;

/// <summary>
/// Stripe credentials and endpoint configuration.
/// </summary>
/// <remarks>
/// WHY none of these have defaults and all of them are required: a billing integration
/// that starts up with a missing secret and discovers it at the first customer's checkout
/// has turned a configuration error into a lost sale. Options validation at startup turns
/// it into a failure to boot, which is loud, immediate, and happens to you rather than to
/// a customer.
/// </remarks>
public sealed class StripeOptions
{
    public const string SectionName = "Stripe";

    /// <summary>
    /// Secret API key. MUST be a test key — see <see cref="Validate"/>.
    /// Supplied via user-secrets or environment, never committed.
    /// </summary>
    [Required]
    public string SecretKey { get; init; } = string.Empty;

    /// <summary>Publishable key, safe to send to the browser.</summary>
    [Required]
    public string PublishableKey { get; init; } = string.Empty;

    /// <summary>
    /// The signing secret for the webhook endpoint ("whsec_...").
    /// </summary>
    /// <remarks>
    /// WHY this is as sensitive as the API key, despite only being used to verify: it is
    /// a symmetric secret. Anyone holding it can FORGE a webhook that passes your
    /// signature check, and your webhook handler is a privileged code path that grants
    /// subscriptions and credits. A leaked whsec is a free-product vulnerability.
    /// </remarks>
    [Required]
    public string WebhookSigningSecret { get; init; } = string.Empty;

    /// <summary>
    /// How much clock skew to tolerate when verifying the webhook timestamp, in seconds.
    /// </summary>
    /// <remarks>
    /// Stripe's signature covers a timestamp specifically to stop replay attacks: an
    /// attacker who captures a valid webhook body and signature cannot resend it tomorrow,
    /// because the timestamp will be outside the tolerance. 300s is Stripe's default. WHY
    /// not raise it when a server's clock is wrong: widening the window widens the replay
    /// window. Fix the clock with NTP instead.
    /// </remarks>
    [Range(0, 600)]
    public long WebhookToleranceSeconds { get; init; } = 300;

    /// <summary>
    /// Mapping from "planKey:interval" to a Stripe price id, e.g. "Pro:Monthly" ->
    /// "price_1Qx...". Populated from configuration in Phase 2.
    /// </summary>
    /// <remarks>
    /// WHY price ids come from configuration rather than the database or source: they are
    /// unique per Stripe account, so a committed value makes the project unrunnable for
    /// anyone but its author. Keeping them here — on the Billing side of the Core
    /// boundary — is also what lets Phase 2 resolve a price id from a plan key the client
    /// sent, without the client ever naming an amount.
    /// </remarks>
    public Dictionary<string, string> PriceIds { get; init; } = [];

    /// <summary>Stripe price id for the one-off credit pack.</summary>
    public string? CreditPackPriceId { get; init; }

    /// <summary>
    /// Refuses to start on anything but a test key.
    /// </summary>
    /// <remarks>
    /// THE CONSTRAINT THIS PROJECT IS BUILT UNDER, enforced in code rather than trusted
    /// to discipline. Meterly is a public reference project: a reader who clones it and
    /// pastes in a live key would otherwise be taking real payments from real cards with
    /// code that has deliberately unimplemented TODOs in its quota arithmetic.
    ///
    /// WHY a prefix check is sufficient: Stripe's key format is documented and stable —
    /// sk_test_/rk_test_ for test mode, sk_live_/rk_live_ for live. There is no ambiguity
    /// and no API call needed.
    ///
    /// WHY this throws rather than logging a warning: a warning in a startup log is a
    /// warning nobody reads until after the first live charge.
    /// </remarks>
    public void Validate()
    {
        if (SecretKey.StartsWith("sk_live_", StringComparison.Ordinal)
            || SecretKey.StartsWith("rk_live_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Meterly is a TEST MODE reference project and refuses to run with a live " +
                "Stripe key. Use a key beginning sk_test_ from the test-mode dashboard.");
        }

        if (!SecretKey.StartsWith("sk_test_", StringComparison.Ordinal)
            && !SecretKey.StartsWith("rk_test_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Stripe:SecretKey does not look like a test key (expected sk_test_ or " +
                $"rk_test_ prefix). Configure it with: dotnet user-secrets set " +
                $"\"Stripe:SecretKey\" \"sk_test_...\"");
        }

        if (!WebhookSigningSecret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Stripe:WebhookSigningSecret must begin with whsec_. The Stripe CLI prints " +
                "one when you run `stripe listen`.");
        }
    }

    /// <summary>True when the configured key is a test key. Drives the UI's test-mode banner.</summary>
    public bool IsTestMode =>
        SecretKey.StartsWith("sk_test_", StringComparison.Ordinal)
        || SecretKey.StartsWith("rk_test_", StringComparison.Ordinal);
}
