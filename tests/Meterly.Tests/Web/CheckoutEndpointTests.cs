using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Meterly.Tests.Web;

/// <summary>
/// Drives POST /billing/checkout through the real application.
/// </summary>
/// <remarks>
/// Most of these are negative tests, which is the right shape for an endpoint that starts
/// a payment: the valuable assertions are about what a caller cannot cause.
/// </remarks>
public class CheckoutEndpointTests
{
    // xUnit wants every cancellable call in a test to carry the test's own token, so a
    // hung HTTP call fails the test instead of hanging the whole run.
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    // ===== Identity comes from the cookie =====

    [Fact]
    public async Task An_anonymous_caller_gets_401_not_a_redirect_to_the_login_page()
    {
        // The default cookie-auth behaviour is a 302 to /Account/SignIn. For an API that
        // is actively harmful: a fetch() follows the redirect, receives 200 and a page of
        // HTML, and the client tries to parse a login form as a checkout session. The
        // failure then surfaces as a JSON parse error a long way from its cause.
        using var factory = new MeterlyWebFactory { IsAuthenticated = false };
        using var client = factory.CreateClient(new()
        {
            AllowAutoRedirect = false,
        });

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-monthly" }), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_cookie_with_no_customer_id_claim_is_rejected()
    {
        // A validly signed cookie from an older build, or one that survived a key
        // rotation. Authenticated, but carrying nothing billing can use.
        using var factory = new MeterlyWebFactory();
        await factory.SeedAsync();
        factory.AuthenticatedCustomerId = null;

        using var client = factory.CreateClient();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-monthly" }), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_cookie_for_a_customer_who_no_longer_exists_is_rejected()
    {
        // Signed does not mean CURRENT. The cookie lasts seven days; in that window the
        // account can be deleted, merged or disabled for fraud. Taking payment details on
        // behalf of a deleted customer is far easier to avoid than to unwind.
        using var factory = new MeterlyWebFactory();
        await factory.SeedAsync();
        factory.AuthenticatedCustomerId = Guid.CreateVersion7();   // never seeded

        using var client = factory.CreateClient();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-monthly" }), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_customer_id_in_the_body_is_ignored_entirely()
    {
        // THE TEST THAT PINS THE RULE. The caller supplies someone else's customer id in
        // the body; the server uses the cookie's. It works, and it bills the signed-in
        // customer — because CheckoutRequest has no customerId field at all, so there is
        // nothing to confuse.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync(
            "/billing/checkout",
            Json(new { planKey = "pro-monthly", customerId = Guid.CreateVersion7(), amount = 1 }),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("pro-monthly", body.GetProperty("planKey").GetString());
    }

    // ===== Price comes from the server =====

    [Fact]
    public async Task A_valid_plan_key_resolves()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-monthly" }), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Pro", body.GetProperty("planName").GetString());
        Assert.Equal(50_000, body.GetProperty("includedCalls").GetInt64());
        Assert.Equal(14, body.GetProperty("trialDays").GetInt32());
    }

    [Fact]
    public async Task The_response_never_contains_the_stripe_price_id()
    {
        // The browser has no use for it, and server-side identifiers echoed back to a
        // client that did not need them end up in screenshots and support tickets.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-monthly" }), Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        Assert.DoesNotContain("price_", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("enterprise-monthly")]
    [InlineData("pro-monthly-cheap")]
    [InlineData("price_pro_monthly_test")]   // posting a real configured price id
    [InlineData("")]
    public async Task An_unknown_plan_key_is_400(string planKey)
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey }), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_missing_plan_key_is_400_not_500()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { }), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_free_plan_is_400_with_its_own_message()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "free-none" }), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("not available", problem.GetProperty("title").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_sellable_plan_with_no_configured_price_is_503_not_400()
    {
        // pro-yearly is deliberately left out of the test configuration. The plan is real
        // and sellable; this deployment just cannot sell it. A 400 would send an operator
        // hunting through client code for a fault that is in appsettings.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-yearly" }), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task The_error_body_does_not_leak_which_prices_are_configured()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Json(new { planKey = "pro-yearly" }), Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        Assert.DoesNotContain("price_", raw, StringComparison.OrdinalIgnoreCase);
    }

    // ===== Method and shape =====

    [Fact]
    public async Task Checkout_is_not_reachable_by_GET()
    {
        // A GET that starts a payment can be triggered by a prefetching browser, a link
        // scanner in a mail gateway, or an <img> tag.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.GetAsync("/billing/checkout", Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task A_form_encoded_post_is_refused()
    {
        // Requiring application/json is a real CSRF defence, not a formality: an HTML form
        // on another site can only send urlencoded, multipart or text/plain, and a
        // cross-origin fetch with a JSON content type triggers a preflight that CORS will
        // refuse. Combined with SameSite=Lax on the auth cookie, a cross-site POST cannot
        // reach this endpoint with credentials attached.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync(
            "/billing/checkout",
            new FormUrlEncodedContent([new KeyValuePair<string, string>("planKey", "pro-monthly")]),
            Ct);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }
}
