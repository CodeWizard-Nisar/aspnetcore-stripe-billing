using Meterly.Billing.Catalog;
using Microsoft.Extensions.Configuration;

namespace Meterly.Tests.Billing;

/// <summary>
/// Proves the catalogue binds from configuration in the shape appsettings.json actually
/// uses — and demonstrates the mistake that shape exists to avoid.
/// </summary>
/// <remarks>
/// WHY bind from configuration in a test rather than trusting the class: every other test
/// in this file constructs PlanCatalogue directly, which skips the binder entirely. The
/// binder is where the interesting failure lives, and it fails SILENTLY — you get an empty
/// or half-populated dictionary and no exception. A class that works perfectly when
/// new-ed up and produces nothing when bound is a genuinely nasty afternoon.
/// </remarks>
public class PlanCatalogueBindingTests
{
    private static PlanCatalogue Bind(string json)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        var configuration = new ConfigurationBuilder()
            .AddJsonStream(stream)
            .Build();

        var catalogue = new PlanCatalogue();
        configuration.GetSection(PlanCatalogue.SectionName).Bind(catalogue);

        return catalogue;
    }

    [Fact]
    public void Binds_from_the_shape_appsettings_json_uses()
    {
        var catalogue = Bind(
            """
            {
              "Plans": {
                "Prices": {
                  "pro-monthly": "price_pro_monthly_test",
                  "scale-yearly": "price_scale_yearly_test"
                }
              }
            }
            """);

        Assert.Equal(2, catalogue.Prices.Count);
        Assert.True(catalogue.Resolve("pro-monthly").IsSuccess);
        Assert.Equal("price_scale_yearly_test", catalogue.Resolve("scale-yearly").Plan!.PriceId);
    }

    [Fact]
    public void A_colon_in_the_key_silently_breaks_the_binding()
    {
        // THE TRAP, demonstrated rather than asserted in a comment.
        //
        // "pro:monthly" looks like the natural separator and is what most people reach for.
        // But ':' is ASP.NET Core's configuration HIERARCHY separator, so this JSON
        // flattens to the path "Plans:Prices:pro:monthly" — which the binder reads as a
        // section "pro" containing a child "monthly", not as a dictionary entry whose key
        // is the literal string "pro:monthly".
        //
        // Note what does NOT happen: no exception, no warning, no startup failure. You get
        // a catalogue that does not contain the plan you configured, and checkout returns
        // 503 for a price id that is sitting right there in appsettings.json.
        var catalogue = Bind(
            """
            {
              "Plans": {
                "Prices": {
                  "pro:monthly": "price_pro_monthly_test"
                }
              }
            }
            """);

        Assert.False(
            catalogue.Resolve("pro:monthly").IsSuccess,
            "a colon-separated key cannot round-trip through the configuration binder");

        Assert.False(
            catalogue.Resolve("pro-monthly").IsSuccess,
            "and it does not quietly arrive under the hyphenated name either");

        // Whatever the binder did produce, it is not a usable price id.
        Assert.DoesNotContain(
            catalogue.Prices,
            entry => entry.Value == "price_pro_monthly_test");
    }

    [Fact]
    public void An_absent_Plans_section_binds_to_an_empty_catalogue_rather_than_throwing()
    {
        // The app must still start with no catalogue at all — someone reading this
        // repository has no Stripe account yet. Checkout then returns 503 and the startup
        // log names what is missing.
        var catalogue = Bind("""{ "Logging": { "LogLevel": { "Default": "Information" } } }""");

        Assert.Empty(catalogue.Prices);
        Assert.Equal(4, catalogue.FindUnconfiguredPlans().Count);
    }

    [Fact]
    public void Environment_variable_style_configuration_also_binds()
    {
        // In Docker and CI the catalogue arrives as environment variables, where ':' is
        // written '__'. The hyphen inside the key survives that unchanged, which is the
        // second reason not to use a colon.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Plans:Prices:pro-monthly"] = "price_from_env",
            })
            .Build();

        var catalogue = new PlanCatalogue();
        configuration.GetSection(PlanCatalogue.SectionName).Bind(catalogue);

        Assert.Equal("price_from_env", catalogue.Resolve("pro-monthly").Plan!.PriceId);
    }

    [Fact]
    public void The_real_appsettings_json_in_this_repository_has_a_valid_catalogue_shape()
    {
        // Reads the committed file, so a typo in the section name or a stray colon fails
        // the build rather than waiting to be discovered at a checkout.
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.Web.json");

        Assert.True(File.Exists(path), $"expected the Web project's appsettings.json at {path}");

        var catalogue = Bind(File.ReadAllText(path));

        // Values are empty placeholders in the committed file — the SHAPE is what matters:
        // every key present must be one the domain recognises.
        Assert.Empty(catalogue.FindUnrecognisedKeys());
        Assert.Equal(4, catalogue.Prices.Count);
    }
}
