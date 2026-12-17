using Meterly.Billing.Catalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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

        return services;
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
