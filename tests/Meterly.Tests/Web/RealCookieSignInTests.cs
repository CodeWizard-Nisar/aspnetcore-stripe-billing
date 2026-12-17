using System.Net;
using System.Text.RegularExpressions;
using Meterly.Billing.Checkout;
using Meterly.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Meterly.Tests.Web;

/// <summary>
/// Signs in through the real Razor page and the real cookie handler, then calls the real
/// billing endpoint.
/// </summary>
/// <remarks>
/// WHY THIS EXISTS, written after it was needed: the other endpoint tests replace cookie
/// authentication with a stub handler so they can steer the principal per test. That is
/// the right call for asserting what the ENDPOINT does with a given identity — but it
/// means the cookie itself is never exercised. Sign-in issuing a cookie, the browser
/// returning it, and the handler decrypting it back into a customer id were all untested,
/// and "every request is 401" is precisely the failure that gap hides.
///
/// A stub is a claim that the thing it replaces works. Somewhere, something has to test
/// the real one.
/// </remarks>
public class RealCookieSignInTests
{
    private sealed class RealAuthFactory : WebApplicationFactory<Program>
    {
        // WHY a field and not an expression inside UseInMemoryDatabase: AddDbContext
        // registers DbContextOptions<T> as SCOPED, so the options lambda runs once per
        // scope — i.e. once per request. Generating the name in there gives every request
        // its own empty database, and sign-in then writes a customer that the next request
        // cannot see. One name per factory, fixed at construction.
        private readonly string _databaseName = $"meterly-cookie-{Guid.CreateVersion7()}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");

            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Meterly"] = "Server=unused;Database=unused;",
                    ["Plans:Prices:pro-monthly"] = "price_pro_monthly_test",
                    ["Stripe:SecretKey"] = "sk_test_meterly_tests_only",
                    ["Stripe:PublishableKey"] = "pk_test_meterly_tests_only",
                    ["Stripe:WebhookSigningSecret"] = "whsec_meterly_tests_only",
                }));

            builder.ConfigureServices(services =>
            {
                var databaseRegistrations = services
                    .Where(d =>
                        d.ServiceType == typeof(DbContextOptions<MeterlyDbContext>)
                        || d.ServiceType == typeof(DbContextOptions)
                        || d.ServiceType == typeof(MeterlyDbContext)
                        || (d.ServiceType.IsGenericType
                            && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal)))
                    .ToList();

                foreach (var registration in databaseRegistrations)
                {
                    services.Remove(registration);
                }

                services.AddDbContext<MeterlyDbContext>(options =>
                    options.UseInMemoryDatabase(_databaseName));

                // Stripe is replaced; authentication is deliberately NOT.
                services.RemoveAll<ICheckoutSessionGateway>();
                services.AddSingleton<ICheckoutSessionGateway, FakeCheckoutSessionGateway>();
            });
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient CreateClient(RealAuthFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            // HTTPS, because the auth cookie is marked Secure. A CookieContainer honours
            // that attribute: over http it accepts the cookie and then never sends it
            // back, so every subsequent request looks unauthenticated. Same reason a
            // browser on http://localhost:5080 would appear permanently signed out.
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = true,
        });

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(
            html,
            """<input name="__RequestVerificationToken" type="hidden" value="([^"]+)" />""");

        Assert.True(match.Success, "could not find the antiforgery token on the sign-in page");

        return match.Groups[1].Value;
    }

    private static async Task<HttpClient> SignInAsync(RealAuthFactory factory, string email)
    {
        var client = CreateClient(factory);

        var page = await client.GetAsync("/Account/SignIn", Ct);
        page.EnsureSuccessStatusCode();

        var token = ExtractAntiforgeryToken(await page.Content.ReadAsStringAsync(Ct));

        var response = await client.PostAsync(
            "/Account/SignIn",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("Email", email),
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
            ]),
            Ct);

        response.EnsureSuccessStatusCode();

        return client;
    }

    [Fact]
    public async Task Signing_in_through_the_real_page_authenticates_the_billing_endpoint()
    {
        // The end-to-end path the browser actually takes.
        using var factory = new RealAuthFactory();
        using var client = await SignInAsync(factory, "cookie-test@example.com");

        var response = await client.PostAsync(
            "/billing/checkout",
            new StringContent(
                """{"planKey":"pro-monthly"}""",
                System.Text.Encoding.UTF8,
                "application/json"),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Signing_in_creates_the_customer_and_the_cookie_carries_its_id()
    {
        using var factory = new RealAuthFactory();
        using var client = await SignInAsync(factory, "brand-new@example.com");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        var customer = await db.Customers.SingleAsync(c => c.Email == "brand-new@example.com", Ct);

        // The endpoint resolving at all proves the cookie decrypted back to this id.
        var response = await client.PostAsync(
            "/billing/checkout",
            new StringContent("""{"planKey":"pro-monthly"}""", System.Text.Encoding.UTF8, "application/json"),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(Guid.Empty, customer.Id);
    }

    [Fact]
    public async Task The_auth_cookie_is_marked_Secure_HttpOnly_and_Lax()
    {
        // Pins the three attributes the sign-in flow depends on. Lax specifically: Strict
        // would withhold the cookie on the return navigation from Stripe Checkout, which
        // is a cross-site top-level GET. Secure is why this whole file talks HTTPS.
        using var factory = new RealAuthFactory();

        // AllowAutoRedirect=false so the Set-Cookie header on the sign-in response is
        // still visible instead of being consumed by the redirect that follows it.
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

        var page = await client.GetAsync("/Account/SignIn", Ct);
        var token = ExtractAntiforgeryToken(await page.Content.ReadAsStringAsync(Ct));

        var response = await client.PostAsync(
            "/Account/SignIn",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("Email", "attributes@example.com"),
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
            ]),
            Ct);

        var authCookie = Assert.Single(
            response.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith("meterly.auth=", StringComparison.Ordinal));

        Assert.Contains("secure", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", authCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", authCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_signing_in_the_billing_endpoint_is_401()
    {
        using var factory = new RealAuthFactory();
        using var client = CreateClient(factory);

        var response = await client.PostAsync(
            "/billing/checkout",
            new StringContent("""{"planKey":"pro-monthly"}""", System.Text.Encoding.UTF8, "application/json"),
            Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_signed_out_customer_returning_from_stripe_is_redirected_to_sign_in()
    {
        // The defect step 6 exposed, and it can only be tested HERE. The other endpoint
        // factory replaces the cookie handler with a stub, so OnRedirectToLogin never runs
        // and a test written against it would pass without exercising the rule at all.
        //
        // The old rule was "any path under /billing gets a 401", which was fine until
        // /billing had pages in it: a customer whose cookie expired while they were paying
        // would come back from Stripe to a bare 401 at the worst possible moment. A
        // browser navigation must get the login page instead.
        using var factory = new RealAuthFactory();

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

        client.DefaultRequestHeaders.Accept.Add(
            new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/html"));

        var page = await client.GetAsync($"/billing/success?attempt={Guid.CreateVersion7()}", Ct);

        Assert.Equal(HttpStatusCode.Found, page.StatusCode);
        Assert.Contains(
            "/Account/SignIn",
            page.Headers.Location?.OriginalString ?? string.Empty,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_api_caller_gets_401_rather_than_a_redirect()
    {
        // The other half of the same rule: fetch() sends Accept: */*, not text/html, and
        // must not be handed a login form to parse as JSON.
        using var factory = new RealAuthFactory();

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

        var response = await client.PostAsync(
            "/billing/checkout",
            new StringContent("""{"planKey":"pro-monthly"}""", System.Text.Encoding.UTF8, "application/json"),
            Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
