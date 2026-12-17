using Meterly.Billing.Catalog;
using Meterly.Billing.Checkout;
using Meterly.Billing.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<StripeOptions>>().Value);

        // Read the key here, at registration, for the same reason the catalogue is: what
        // we are about to build depends on it, and a key that changes under a half-finished
        // checkout is not a scenario worth supporting.
        var stripeOptions = configuration
            .GetSection(StripeOptions.SectionName)
            .Get<StripeOptions>() ?? new StripeOptions();

        if (stripeOptions.IsConfigured)
        {
            // Validate before building anything. This throws on a live key, which is the
            // one failure this project refuses to be lenient about.
            stripeOptions.Validate();

            services.AddSingleton(BuildClient(stripeOptions));
            services.AddSingleton<ICheckoutSessionGateway, StripeCheckoutSessionGateway>();
        }
        else
        {
            // No key: the app still starts, and checkout returns 503 rather than throwing.
            // Same trade as the empty plan catalogue — someone reading this repository
            // should be able to clone it and run it before they have a Stripe account.
            services.AddSingleton<ICheckoutSessionGateway, UnconfiguredCheckoutSessionGateway>();
        }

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
