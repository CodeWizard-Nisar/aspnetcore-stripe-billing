using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Meterly.Billing.Catalog;
using Meterly.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Tests.Web;

/// <summary>
/// The pricing page's buttons must emit plan keys the server actually accepts.
/// </summary>
/// <remarks>
/// WHY this is worth a test rather than being obvious: the key is assembled in a Razor
/// template from two enum values and a literal hyphen, and the server resolves it through
/// a parser that requires exactly two lowercase segments. Those two pieces of code are in
/// different languages, in different projects, with no shared type between them — the
/// compiler cannot tell you they disagree. The failure mode is a 400 "Unknown plan" from a
/// button the user did nothing wrong to click, which reads as a server bug.
///
/// This is the seam that Phase 2's whole design creates: an opaque key is excellent for
/// security precisely because the client cannot interpret it, which also means the client
/// cannot be told by the compiler when it gets it wrong. A test is the substitute.
/// </remarks>
public class CheckoutButtonMarkupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The pricing page renders Plan ROWS, so the domain catalogue has to be in the
    /// database before there is anything to assert about. In the real app Program.cs does
    /// this at startup in Development.
    /// </summary>
    private static async Task SeedPlansAsync(MeterlyWebFactory factory)
    {
        await factory.SeedAsync();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        await PlanSeeder.SeedAsync(db, Ct);
    }

    [Fact]
    public async Task Every_plan_key_on_the_pricing_page_resolves_in_the_catalogue()
    {
        using var factory = new MeterlyWebFactory();
        await SeedPlansAsync(factory);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var html = await client.GetStringAsync("/", Ct);

        var keys = Regex
            .Matches(html, "data-plan-key=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.NotEmpty(keys);

        var catalogue = factory.Services.GetRequiredService<PlanCatalogue>();

        foreach (var key in keys)
        {
            var lookup = catalogue.Resolve(key);

            // PriceNotConfigured is fine — pro-yearly has no price in the test factory and
            // that is a configuration state, not a malformed key. UnknownPlanKey is the
            // failure this test exists to catch.
            Assert.True(
                lookup.Outcome is PlanResolution.Ok or PlanResolution.PriceNotConfigured,
                $"The pricing page renders plan key '{key}', which the catalogue rejects " +
                $"as {lookup.Outcome}. The Razor template and PlanCatalogue disagree.");
        }
    }

    [Fact]
    public async Task The_free_plan_is_not_offered_as_a_purchase()
    {
        // The endpoint returns 400 for free-none. If the page offered a button for it, the
        // UI and the server would be contradicting each other in front of a customer.
        using var factory = new MeterlyWebFactory();
        await SeedPlansAsync(factory);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var html = await client.GetStringAsync("/", Ct);

        Assert.DoesNotContain("data-plan-key=\"free-none\"", html, StringComparison.Ordinal);
    }
}
