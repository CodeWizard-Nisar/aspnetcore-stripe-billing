using System.Net;
using System.Text.RegularExpressions;
using Meterly.Billing.Checkout;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Meterly.Tests.Web;

/// <summary>
/// The admin webhook log, through the real cookie and the real authorization policy.
/// </summary>
/// <remarks>
/// WHY THE REAL COOKIE AND NOT THE STUB HANDLER the other page tests use: the thing under
/// test here IS the chain. A configured email becomes a claim at sign-in, the claim satisfies
/// a policy, the policy guards the page. Stub the authentication and every link in that chain
/// is assumed rather than exercised — and "the admin page is reachable by any signed-in
/// customer" is exactly the failure a stub hides, because the stub is what decides who the
/// customer is.
///
/// This page is the one worth paying for a slower test. It renders every customer's billing
/// activity.
/// </remarks>
public class AdminWebhookLogTests
{
    private const string AdminEmail = "admin@example.com";
    private const string CustomerEmail = "customer@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The real application, on SQLite, with a configured administrator.
    /// </summary>
    /// <remarks>
    /// SQLite rather than the EF in-memory provider because the requeue is an
    /// ExecuteUpdateAsync, which the in-memory provider does not implement at all. A test of
    /// requeue against it does not fail with a wrong answer; it throws.
    /// </remarks>
    private sealed class AdminFactory(params string[] adminEmails) : WebApplicationFactory<Program>
    {
        private SqliteDatabase? _sqlite;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");

            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Meterly"] = "Server=unused;Database=unused;",
                    ["Plans:Prices:pro-monthly"] = "price_pro_monthly_test",
                    ["Stripe:SecretKey"] = "sk_test_meterly_tests_only",
                    ["Stripe:PublishableKey"] = "pk_test_meterly_tests_only",
                    ["Stripe:WebhookSigningSecret"] = "whsec_meterly_tests_only",
                };

                for (var i = 0; i < adminEmails.Length; i++)
                {
                    settings[$"Admin:Emails:{i}"] = adminEmails[i];
                }

                config.AddInMemoryCollection(settings);
            });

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

                _sqlite = new SqliteDatabase();

                services.AddDbContext<MeterlyDbContext>(options => options
                    .UseSqlite(_sqlite.Connection)
                    .ReplaceService<IModelCustomizer, SqliteModelCustomizer>());

                // Stripe is replaced; authentication is deliberately NOT.
                services.RemoveAll<ICheckoutSessionGateway>();
                services.AddSingleton<ICheckoutSessionGateway, FakeCheckoutSessionGateway>();
            });
        }

        public async Task<WebhookEvent> SeedEventAsync(
            string stripeEventId,
            WebhookProcessingStatus status,
            string eventType = "customer.subscription.updated",
            string payload = """{"id":"evt_x","object":"event","data":{"object":{"customer_email":"SECRET_PAYLOAD_MARKER"}}}""")
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

            var now = DateTimeOffset.UtcNow;

            var stored = new WebhookEvent(
                stripeEventId: stripeEventId,
                eventType: eventType,
                payload: payload,
                eventCreatedAt: now,
                receivedAt: now,
                apiVersion: "2025-10-29.clover",
                isLiveMode: false);

            // Driven to the target status through the entity's own transitions rather than by
            // assigning the column, so the seeded row is one the application could really have
            // produced.
            switch (status)
            {
                case WebhookProcessingStatus.DeadLettered:
                    stored.BeginAttempt(now);
                    stored.MarkDeadLettered(now, "handler kept throwing");
                    break;
                case WebhookProcessingStatus.Skipped:
                    stored.MarkSkipped(now, "no handler is registered");
                    break;
                case WebhookProcessingStatus.Processed:
                    stored.BeginAttempt(now);
                    stored.MarkProcessed(now);
                    break;
                case WebhookProcessingStatus.Processing:
                    stored.BeginAttempt(now);
                    break;
            }

            db.WebhookEvents.Add(stored);
            await db.SaveChangesAsync(Ct);

            return stored;
        }

        public async Task<WebhookEvent> ReadEventAsync(string stripeEventId)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

            return await db.WebhookEvents
                .AsNoTracking()
                .SingleAsync(e => e.StripeEventId == stripeEventId, Ct);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (disposing)
            {
                _sqlite?.Dispose();
                _sqlite = null;
            }
        }
    }

    // ===== authorization =====

    [Fact]
    public async Task An_anonymous_browser_is_sent_to_sign_in()
    {
        using var factory = new AdminFactory(AdminEmail);
        using var client = CreateClient(factory, followRedirects: false);

        var response = await Browser(client).GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/SignIn", response.Headers.Location?.OriginalString ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_signed_in_customer_who_is_not_an_admin_is_refused()
    {
        // THE TEST THAT MATTERS MOST ON THIS PAGE. Authentication is not authorization: a
        // perfectly valid customer cookie must not open the log of every customer's billing.
        using var factory = new AdminFactory(AdminEmail);
        using var client = await SignInAsync(factory, CustomerEmail, followRedirects: false);

        var response = await Browser(client).GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/AccessDenied", response.Headers.Location?.OriginalString ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_non_browser_caller_who_is_not_an_admin_gets_403_not_a_redirect()
    {
        // A fetch() or a script asked for no HTML, so a 302 to a page it cannot render would
        // arrive as a 200 full of markup. Same reasoning as the 401-versus-302 split on the
        // billing endpoints.
        using var factory = new AdminFactory(AdminEmail);
        using var client = await SignInAsync(factory, CustomerEmail, followRedirects: false);

        var response = await client.GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_configured_admin_can_open_the_log()
    {
        using var factory = new AdminFactory(AdminEmail);
        using var client = await SignInAsync(factory, AdminEmail);

        var response = await client.GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Webhook inbox", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_list_is_matched_case_insensitively()
    {
        // Nobody types their own address with consistent capitals, and an admin locked out by
        // a capital letter debugs the policy rather than the comparison.
        using var factory = new AdminFactory("Admin@Example.com");
        using var client = await SignInAsync(factory, AdminEmail);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Admin/Webhooks", Ct)).StatusCode);
    }

    [Fact]
    public async Task With_no_admins_configured_nobody_can_open_the_log()
    {
        // A fresh clone ships an empty list, so the most sensitive page in the application is
        // unreachable until somebody deliberately opens it.
        using var factory = new AdminFactory();
        using var client = await SignInAsync(factory, AdminEmail, followRedirects: false);

        var response = await client.GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_blank_entry_in_the_admin_list_does_not_admit_anybody()
    {
        // An empty string left behind while editing an appsettings array must not become
        // "everyone matches".
        using var factory = new AdminFactory("", "   ");
        using var client = await SignInAsync(factory, CustomerEmail, followRedirects: false);

        var response = await client.GetAsync("/Admin/Webhooks", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task The_admin_link_appears_only_for_an_admin()
    {
        using var adminFactory = new AdminFactory(AdminEmail);
        using var adminClient = await SignInAsync(adminFactory, AdminEmail);

        Assert.Contains(
            "/Admin/Webhooks",
            await (await adminClient.GetAsync("/", Ct)).Content.ReadAsStringAsync(Ct),
            StringComparison.Ordinal);

        using var customerFactory = new AdminFactory(AdminEmail);
        using var customerClient = await SignInAsync(customerFactory, CustomerEmail);

        Assert.DoesNotContain(
            "/Admin/Webhooks",
            await (await customerClient.GetAsync("/", Ct)).Content.ReadAsStringAsync(Ct),
            StringComparison.Ordinal);
    }

    // ===== the log itself =====

    [Fact]
    public async Task The_log_shows_the_status_attempt_count_and_last_error()
    {
        using var factory = new AdminFactory(AdminEmail);
        await factory.SeedEventAsync("evt_dead", WebhookProcessingStatus.DeadLettered);
        using var client = await SignInAsync(factory, AdminEmail);

        var html = await (await client.GetAsync("/Admin/Webhooks", Ct)).Content.ReadAsStringAsync(Ct);

        Assert.Contains("evt_dead", html, StringComparison.Ordinal);
        Assert.Contains("DeadLettered", html, StringComparison.Ordinal);
        Assert.Contains("handler kept throwing", html, StringComparison.Ordinal);
        Assert.Contains("customer.subscription.updated", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_log_never_renders_the_payload()
    {
        // THE SECURITY PROPERTY OF THIS PAGE, asserted rather than assumed. Each payload is a
        // verbatim Stripe event: customer emails, amounts, provider ids, for every customer.
        // The page model projects to a record WITHOUT the payload field, so it is not in the
        // query, not in memory and not reachable from the view — but "not reachable" is one
        // careless property away from false, and this is what notices.
        using var factory = new AdminFactory(AdminEmail);
        await factory.SeedEventAsync("evt_private", WebhookProcessingStatus.Processed);
        using var client = await SignInAsync(factory, AdminEmail);

        var html = await (await client.GetAsync("/Admin/Webhooks", Ct)).Content.ReadAsStringAsync(Ct);

        Assert.Contains("evt_private", html, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_PAYLOAD_MARKER", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_status_filter_narrows_the_list()
    {
        using var factory = new AdminFactory(AdminEmail);
        await factory.SeedEventAsync("evt_dead", WebhookProcessingStatus.DeadLettered);
        await factory.SeedEventAsync("evt_ok", WebhookProcessingStatus.Processed);
        using var client = await SignInAsync(factory, AdminEmail);

        var html = await (await client.GetAsync("/Admin/Webhooks?status=DeadLettered", Ct))
            .Content.ReadAsStringAsync(Ct);

        Assert.Contains("evt_dead", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evt_ok", html, StringComparison.Ordinal);
    }

    // ===== requeue =====

    [Fact]
    public async Task A_dead_lettered_row_can_be_requeued()
    {
        using var factory = new AdminFactory(AdminEmail);
        var seeded = await factory.SeedEventAsync("evt_dead", WebhookProcessingStatus.DeadLettered);
        using var client = await SignInAsync(factory, AdminEmail);

        var response = await PostRequeueAsync(client, seeded.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = await factory.ReadEventAsync("evt_dead");

        Assert.Equal(WebhookProcessingStatus.Pending, stored.Status);
        Assert.Null(stored.ProcessedAt);
        Assert.Null(stored.NextAttemptAt);

        // NOT RESET, deliberately. A human said "try once more", not "start the eight retries
        // again". The row gets one further attempt and dead-letters immediately if the cause
        // was not actually fixed, instead of burning two more hours discovering that.
        Assert.Equal(1, stored.AttemptCount);
    }

    [Fact]
    public async Task A_skipped_row_can_be_requeued()
    {
        // The reason for a skip can be fixed — a handler added, a price configured — so these
        // are requeueable too.
        using var factory = new AdminFactory(AdminEmail);
        var seeded = await factory.SeedEventAsync("evt_skipped", WebhookProcessingStatus.Skipped);
        using var client = await SignInAsync(factory, AdminEmail);

        await PostRequeueAsync(client, seeded.Id);

        Assert.Equal(WebhookProcessingStatus.Pending, (await factory.ReadEventAsync("evt_skipped")).Status);
    }

    [Theory]
    [InlineData(WebhookProcessingStatus.Processed)]
    [InlineData(WebhookProcessingStatus.Processing)]
    public async Task A_row_that_is_not_terminal_and_unapplied_is_left_alone(WebhookProcessingStatus status)
    {
        // Processing above all: a worker may hold the claim right now, and setting it back to
        // Pending would have the event applied twice concurrently — once by the worker that
        // still thinks it owns the row, once by whichever worker picks up the freed one.
        //
        // The guard is in the UPDATE's WHERE clause rather than in an if, for the same reason
        // the processor's claim is: load, check, save leaves a window the worker can win.
        using var factory = new AdminFactory(AdminEmail);
        var seeded = await factory.SeedEventAsync("evt_busy", status);
        using var client = await SignInAsync(factory, AdminEmail);

        var response = await PostRequeueAsync(client, seeded.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "not in a state that can be requeued",
            await response.Content.ReadAsStringAsync(Ct),
            StringComparison.Ordinal);

        Assert.Equal(status, (await factory.ReadEventAsync("evt_busy")).Status);
    }

    [Fact]
    public async Task Requeue_without_an_antiforgery_token_is_refused()
    {
        // Without this, any page on the internet could requeue events using a logged-in
        // admin's cookie. Razor Pages validates the token on POST by default — "by default"
        // being precisely the kind of thing that stops being true after somebody adjusts a
        // filter, which is why it is asserted rather than trusted.
        using var factory = new AdminFactory(AdminEmail);
        var seeded = await factory.SeedEventAsync("evt_dead", WebhookProcessingStatus.DeadLettered);
        using var client = await SignInAsync(factory, AdminEmail);

        var response = await client.PostAsync(
            $"/Admin/Webhooks?handler=Requeue&id={seeded.Id}",
            new FormUrlEncodedContent([]),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            WebhookProcessingStatus.DeadLettered,
            (await factory.ReadEventAsync("evt_dead")).Status);
    }

    [Fact]
    public async Task A_customer_cannot_requeue_even_with_a_valid_token()
    {
        // The token proves the request came from our own page, not that the sender is allowed
        // to send it. Antiforgery is not authorization, and conflating the two is how a CSRF
        // defence gets mistaken for a permission check.
        using var adminFactory = new AdminFactory(AdminEmail);
        var seeded = await adminFactory.SeedEventAsync("evt_dead", WebhookProcessingStatus.DeadLettered);

        using var adminClient = await SignInAsync(adminFactory, AdminEmail);
        var token = ExtractAntiforgeryToken(
            await (await adminClient.GetAsync("/Admin/Webhooks", Ct)).Content.ReadAsStringAsync(Ct));

        using var customerClient = await SignInAsync(adminFactory, CustomerEmail, followRedirects: false);

        var response = await customerClient.PostAsync(
            $"/Admin/Webhooks?handler=Requeue&id={seeded.Id}",
            new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", token)]),
            Ct);

        Assert.True(
            response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest,
            $"expected the request to be refused, got {(int)response.StatusCode}");

        Assert.Equal(
            WebhookProcessingStatus.DeadLettered,
            (await adminFactory.ReadEventAsync("evt_dead")).Status);
    }

    // ===== plumbing =====

    private static HttpClient CreateClient(AdminFactory factory, bool followRedirects = true) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            // HTTPS, because the auth cookie is marked Secure: over http a CookieContainer
            // accepts it and then never sends it back, so every request looks signed out.
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = followRedirects,
        });

    /// <summary>Adds the Accept header a real browser navigation sends.</summary>
    /// <remarks>
    /// The redirect-versus-status-code decision is keyed on what the caller said it can
    /// render, so a test asserting the redirect has to actually ask for HTML. A bare
    /// HttpClient sends no Accept header at all and is treated as an API caller.
    /// </remarks>
    private static HttpClient Browser(HttpClient client)
    {
        client.DefaultRequestHeaders.Remove("Accept");
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml");

        return client;
    }

    private static async Task<HttpClient> SignInAsync(
        AdminFactory factory,
        string email,
        bool followRedirects = true)
    {
        var client = CreateClient(factory, followRedirects);

        var page = await client.GetAsync("/Account/SignIn", Ct);
        page.EnsureSuccessStatusCode();

        var token = ExtractAntiforgeryToken(await page.Content.ReadAsStringAsync(Ct));

        var response = await client.PostAsync(
            "/Account/SignIn",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("Email", email),
            ]),
            Ct);

        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect,
            $"sign-in returned {(int)response.StatusCode}");

        return client;
    }

    private static async Task<HttpResponseMessage> PostRequeueAsync(HttpClient client, Guid id)
    {
        var page = await client.GetAsync("/Admin/Webhooks", Ct);
        page.EnsureSuccessStatusCode();

        var token = ExtractAntiforgeryToken(await page.Content.ReadAsStringAsync(Ct));

        return await client.PostAsync(
            $"/Admin/Webhooks?handler=Requeue&id={id}",
            new FormUrlEncodedContent([new KeyValuePair<string, string>("__RequestVerificationToken", token)]),
            Ct);
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(
            html,
            """<input name="__RequestVerificationToken" type="hidden" value="([^"]+)" />""");

        Assert.True(match.Success, "could not find an antiforgery token on the page");

        return match.Groups[1].Value;
    }
}
