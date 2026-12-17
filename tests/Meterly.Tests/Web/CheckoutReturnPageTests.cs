using System.Net;
using System.Net.Http.Headers;
using Meterly.Core.Checkout;
using Meterly.Core.Customers;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Tests.Web;

/// <summary>
/// Step 6: the return pages show a message and grant nothing.
/// </summary>
public class CheckoutReturnPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> StartCheckoutAsync(MeterlyWebFactory factory, HttpClient client)
    {
        var response = await client.PostAsync(
            "/billing/checkout",
            new StringContent(
                """{"planKey":"pro-monthly"}""",
                System.Text.Encoding.UTF8,
                "application/json"),
            Ct);

        response.EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        return (await db.CheckoutAttempts.AsNoTracking().SingleAsync(Ct)).Id;
    }

    [Fact]
    public async Task The_success_page_renders_the_attempt_without_completing_it()
    {
        // The assertion that matters: visiting the page does NOT advance the status. Only
        // the webhook may do that.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var attemptId = await StartCheckoutAsync(factory, client);

        var page = await client.GetAsync($"/billing/success?attempt={attemptId}", Ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();
        var attempt = await db.CheckoutAttempts.AsNoTracking().SingleAsync(Ct);

        Assert.Equal(CheckoutAttemptStatus.SessionCreated, attempt.Status);
        Assert.Null(attempt.CompletedAt);
    }

    [Fact]
    public async Task Hitting_the_success_page_repeatedly_changes_nothing()
    {
        // Browsers prefetch, users refresh and bookmark. A page that fulfils on GET
        // fulfils several times.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var attemptId = await StartCheckoutAsync(factory, client);

        for (var i = 0; i < 3; i++)
        {
            await client.GetAsync($"/billing/success?attempt={attemptId}", Ct);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();
        var attempt = await db.CheckoutAttempts.AsNoTracking().SingleAsync(Ct);

        Assert.Equal(CheckoutAttemptStatus.SessionCreated, attempt.Status);
    }

    [Fact]
    public async Task A_made_up_attempt_id_renders_a_message_and_grants_nothing()
    {
        // The URL is a plain GET with no secret in it. Anyone can type one.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var page = await client.GetAsync($"/billing/success?attempt={Guid.CreateVersion7()}", Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("could not find that checkout", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Another_customers_attempt_is_not_readable()
    {
        // GUID v7 is timestamp-prefixed, so ids are guessable enough that an unscoped
        // lookup would let any account walk other people's checkout history.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        Guid strangersAttemptId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

            var stranger = new Customer("stranger@example.com", "Stranger");
            var attempt = new CheckoutAttempt(stranger, "scale-monthly", "price_scale_monthly_test");

            db.Customers.Add(stranger);
            db.CheckoutAttempts.Add(attempt);
            await db.SaveChangesAsync(Ct);

            strangersAttemptId = attempt.Id;
        }

        var page = await client.GetAsync($"/billing/success?attempt={strangersAttemptId}", Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("could not find that checkout", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("scale-monthly", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_cancel_page_does_not_fail_the_attempt()
    {
        // The mirror-image temptation. Coming back here only means the browser returned;
        // the session may still be open in another tab and can still take money.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        var attemptId = await StartCheckoutAsync(factory, client);

        var page = await client.GetAsync($"/billing/cancel?attempt={attemptId}", Ct);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();
        var attempt = await db.CheckoutAttempts.AsNoTracking().SingleAsync(Ct);

        Assert.Equal(CheckoutAttemptStatus.SessionCreated, attempt.Status);
        Assert.Null(attempt.FailedAt);
    }
}
