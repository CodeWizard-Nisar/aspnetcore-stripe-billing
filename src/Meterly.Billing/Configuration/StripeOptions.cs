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

    // NOTE: price ids used to live here. They moved to
    // Meterly.Billing.Catalog.PlanCatalogue, bound from the "Plans" section.
    //
    // WHY the split: this class holds CREDENTIALS — things that must never be logged,
    // never be committed, and that come from user-secrets. The catalogue holds
    // IDENTIFIERS, which are not secret and belong in appsettings.json in plain sight,
    // visible in source control where a reviewer can check them against the dashboard.
    // Mixing the two forces you to treat a harmless price id as a secret, or a secret as
    // harmless. One options class per trust level.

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

    /// <summary>
    /// Whether this deployment has a secret key at all.
    /// </summary>
    /// <remarks>
    /// Deliberately only checks for presence, not validity: <see cref="Validate"/> judges
    /// the key, and the two questions have different answers. "No key" is a reference
    /// project someone has just cloned, and the right response is a 503 that explains
    /// itself. "A live key" is a mistake that must stop the process. Collapsing them into
    /// one check means either the clone will not run or the mistake gets a 503.
    /// </remarks>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey);

    /// <summary>
    /// Whether this deployment can verify webhook signatures at all.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="IsConfigured"/> because the two secrets are obtained at
    /// different moments and fail differently. The secret key comes from the dashboard the
    /// moment you make an account; the signing secret is printed by `stripe listen` and
    /// changes every time you restart it, so "I have a key but no current whsec" is the
    /// normal state of a developer's machine between terminal sessions.
    ///
    /// WHY THERE IS NO "JUST SKIP VERIFICATION IF IT IS MISSING" BRANCH anywhere in this
    /// codebase: that branch is a complete authentication bypass on the most privileged
    /// endpoint in the application, and it is reached by *deleting a line of config* — which
    /// is to say, by accident, in an environment nobody is watching. An unverifiable webhook
    /// endpoint must refuse to process, and it must refuse in a way that Stripe retries
    /// (503), so that the events are still waiting once the secret is put back.
    /// </remarks>
    public bool IsWebhookConfigured => !string.IsNullOrWhiteSpace(WebhookSigningSecret);
}
