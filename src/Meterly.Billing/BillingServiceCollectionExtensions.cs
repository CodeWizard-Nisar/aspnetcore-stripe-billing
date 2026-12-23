using Meterly.Billing.Catalog;
using Meterly.Billing.Checkout;
using Meterly.Billing.Configuration;
using Meterly.Billing.Webhooks;
using Meterly.Billing.Webhooks.Handlers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;

namespace Meterly.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the plan catalogue and reports configuration problems at startup.
    /// </summary>
    public static IServiceCollection AddMeterlyBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services
            .AddOptions<PlanCatalogue>()
            .Bind(configuration.GetSection(PlanCatalogue.SectionName));

        // Resolve the catalogue as a plain singleton too, so call sites take
        // PlanCatalogue rather than IOptions<PlanCatalogue>.
        //
        // WHY not IOptionsSnapshot: price ids must not change under a checkout that is
        // half-finished. A reload between "resolve the price" and "create the session"
        // would charge a price nobody chose. Options read once at startup is the
        // conservative choice for anything that decides an amount of money.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<PlanCatalogue>>().Value);

        services
            .AddOptions<StripeOptions>()
            .Bind(configuration.GetSection(StripeOptions.SectionName));

        // Resolved through IOptions, and validated on the way out.
        //
        // WHY Validate() LIVES HERE RATHER THAN AT REGISTRATION TIME, which is where Phase 2
        // put it: configuration read during AddMeterlyBilling is read TOO EARLY. A host can
        // add configuration sources after the service registrations run — WebApplicationFactory
        // does exactly that, and so does anything layering a remote configuration provider —
        // and `configuration.Get<StripeOptions>()` at registration time cannot see them. The
        // consequence was not theoretical: the committed appsettings.json ships empty Stripe
        // values, so under the test host every key read at registration time was blank.
        //
        // A live-key guard that silently does not run under some hosting arrangement is worse
        // than no guard, because it is trusted. Hanging it off the resolve means it runs
        // against the configuration the application actually ended up with, and Program.cs
        // resolves this at startup, so it still fires before the first request.
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<StripeOptions>>().Value;

            if (options.IsConfigured)
            {
                options.Validate();
            }

            return options;
        });

        // Both Stripe-facing implementations are chosen when they are first RESOLVED, not
        // when they are registered, for the reason above. Singleton, so the choice is still
        // made exactly once per process — a key that changes under a half-finished checkout
        // is not a scenario worth supporting.
        services.AddSingleton(sp => BuildClient(sp.GetRequiredService<StripeOptions>()));

        services.AddSingleton<ICheckoutSessionGateway>(sp =>
            sp.GetRequiredService<StripeOptions>().IsConfigured
                ? ActivatorUtilities.CreateInstance<StripeCheckoutSessionGateway>(sp)

                // No key: the app still starts, and checkout returns 503 rather than throwing.
                // Same trade as the empty plan catalogue — someone reading this repository
                // should be able to clone it and run it before they have a Stripe account.
                : ActivatorUtilities.CreateInstance<UnconfiguredCheckoutSessionGateway>(sp));

        // The webhook verifier is chosen by a DIFFERENT condition from the gateway above, and
        // the difference is the point. Checkout needs the secret key; verification needs the
        // signing secret. They are separate secrets, obtained at separate moments, and a
        // deployment can genuinely have one and not the other — `stripe listen` prints a new
        // whsec every time it starts, so a developer's machine is in that state regularly.
        // One combined "is Stripe set up?" flag would make a missing signing secret present
        // itself as a broken checkout button.
        services.AddSingleton<IWebhookSignatureVerifier>(sp =>
            sp.GetRequiredService<StripeOptions>().IsWebhookConfigured
                ? ActivatorUtilities.CreateInstance<StripeWebhookSignatureVerifier>(sp)
                : ActivatorUtilities.CreateInstance<UnconfiguredWebhookSignatureVerifier>(sp));

        // TryAdd, so a test can register its own schedule before calling this and have it
        // respected. The defaults are the policy; the seam is for pinning behaviour, not for
        // configuring retry timing per environment.
        services.TryAddSingleton<WebhookRetryPolicy>();

        // SCOPED, because handlers are scoped: the registry resolves IWebhookEventHandler from
        // whatever scope it was built in, and step 4's handlers each need a DbContext. A
        // singleton registry would capture handlers from the root scope and hand every event a
        // DbContext that lives as long as the process.
        services.AddScoped<WebhookEventHandlerRegistry>();

        // THE HANDLERS. Registered against the interface, because the registry asks for
        // IEnumerable<IWebhookEventHandler> — register a concrete type and it resolves to an
        // empty registry, which presents not as a startup failure but as every event being
        // quietly marked Skipped.
        //
        // Scoped, so each event's handler gets the DbContext of the scope the processor opened
        // for it. A singleton handler would capture one DbContext for the life of the process
        // and accumulate tracked entities until it died.
        services.AddScoped<IWebhookEventHandler, CheckoutSessionCompletedHandler>();
        services.AddScoped<IWebhookEventHandler, CheckoutSessionExpiredHandler>();
        services.AddScoped<IWebhookEventHandler, SubscriptionLifecycleHandler>();

        // Singleton, and it creates a scope per event itself. See the remarks on the class.
        services.AddSingleton<WebhookProcessor>();

        return services;
    }

    /// <summary>
    /// Builds the Stripe client with a bounded retry policy.
    /// </summary>
    /// <remarks>
    /// MaxNetworkRetries = 2, and the number matters in both directions.
    ///
    /// Zero is wrong because a dropped connection or a 500 from Stripe is usually
    /// transient, and failing a purchase on the first blip loses a sale for no reason.
    /// Ten is wrong because this retry happens inside a request a human is waiting on:
    /// each attempt carries Stripe's own timeout, and ten of them is a browser spinning
    /// for minutes before it is told something went wrong. Two is a compromise biased
    /// toward telling the customer quickly.
    ///
    /// The retries are only safe BECAUSE of the idempotency key. Stripe's SDK resends the
    /// same key on each attempt, so a retry after a response was lost in transit replays
    /// the original answer instead of creating a second session. Turn the key off and these
    /// retries become a way to charge someone twice.
    ///
    /// Note also WHAT the SDK retries: connection failures, 429s and 5xx. It does not retry
    /// a 4xx, because a request Stripe actively rejected will be rejected identically the
    /// second time. That distinction is the whole of step 5.
    /// </remarks>
    private static StripeClient BuildClient(StripeOptions options) =>
        new(
            options.SecretKey,
            httpClient: new SystemNetHttpClient(maxNetworkRetries: 2));

    /// <summary>
    /// States which Stripe mode this process is in, once, at startup.
    /// </summary>
    /// <remarks>
    /// WHY bother, when StripeOptions.Validate already refuses live keys: the refusal is
    /// the safety net, and this is the thing a human reads. "Test mode" in the first ten
    /// lines of the log is how somebody looking at an unfamiliar environment knows what
    /// they are looking at before they start clicking buy buttons.
    /// </remarks>
    public static void LogStripeConfiguration(StripeOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.IsConfigured)
        {
            logger.LogWarning(
                "Stripe is not configured: no secret key found. The app will run and the " +
                "pricing page will render, but checkout returns 503. Set it with: " +
                "dotnet user-secrets set \"Stripe:SecretKey\" \"sk_test_...\" " +
                "--project src/Meterly.Web");

            return;
        }

        logger.LogInformation(
            "Stripe configured in TEST mode. No real money can move from this process.");

        if (!options.IsWebhookConfigured)
        {
            // Unreachable while StripeOptions.Validate insists on a whsec_ prefix whenever a
            // secret key is present — kept because that guard is one edit away from being
            // relaxed, and the failure it would uncover (every webhook 503s, billing state
            // silently stops advancing) is one nobody would connect to a config change.
            logger.LogCritical(
                "Stripe:WebhookSigningSecret is NOT configured. Webhook deliveries will be " +
                "rejected with 503 and no subscription state will advance.");
        }
    }

    /// <summary>
    /// Logs catalogue misconfiguration once, at startup.
    /// </summary>
    /// <remarks>
    /// WHY WARN RATHER THAN REFUSE TO START, which is what a production system should do:
    /// this is a public reference project, and someone cloning it to read the code has no
    /// Stripe account yet. Hard-failing would mean the app cannot run at all until they
    /// have created five prices, which is a terrible first five minutes. So the catalogue
    /// may be empty, the app starts, and checkout returns a 503 that says exactly what is
    /// missing.
    ///
    /// In a real product, invert this: fail the startup probe. A deployment that cannot
    /// sell anything should not pass its health check and take traffic. The trade here is
    /// deliberate and the comment is the record of it.
    /// </remarks>
    public static void LogCatalogueConfiguration(PlanCatalogue catalogue, ILogger logger)
    {
        var unconfigured = catalogue.FindUnconfiguredPlans();
        var unrecognised = catalogue.FindUnrecognisedKeys();

        if (unconfigured.Count > 0)
        {
            logger.LogWarning(
                "Plan catalogue: no Stripe price id configured for {Count} plan(s): {Plans}. " +
                "Checkout for these returns 503 until configured. Set them with: " +
                "dotnet user-secrets set \"Plans:Prices:<plan-key>\" \"price_...\" " +
                "--project src/Meterly.Web",
                unconfigured.Count,
                string.Join(", ", unconfigured));
        }

        if (unrecognised.Count > 0)
        {
            // Louder than the above, because this one means a price id IS configured and
            // points at something the domain does not sell. Left alone it can take a real
            // payment for a plan with no Plan row to attach a subscription to.
            logger.LogError(
                "Plan catalogue: {Count} configured key(s) do not match any plan Meterly " +
                "sells and will never be used: {Keys}. Check for a typo — valid keys are " +
                "built as '<tier>-<interval>', all lowercase, e.g. 'pro-monthly'.",
                unrecognised.Count,
                string.Join(", ", unrecognised));
        }

        if (unconfigured.Count == 0 && unrecognised.Count == 0 && catalogue.Prices.Count > 0)
        {
            logger.LogInformation(
                "Plan catalogue: {Count} plan(s) configured and matched to the domain catalogue.",
                catalogue.Prices.Count);
        }
    }
}
