using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Meterly.Web.Authentication;

public static class AuthenticationSetup
{
    /// <summary>
    /// Cookie authentication, deliberately minimal.
    /// </summary>
    /// <remarks>
    /// This is NOT a model authentication system and does not try to be. There are no
    /// passwords, no lockout and no email confirmation, because none of those teach
    /// anything about Stripe and all of them would bury the billing code. A real product
    /// puts ASP.NET Core Identity or an external IdP here. What matters for Meterly is
    /// only that a request arrives carrying a customer identity the SERVER established.
    /// </remarks>
    public static IServiceCollection AddMeterlyAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<AdminOptions>()
            .Bind(configuration.GetSection(AdminOptions.SectionName));

        // Resolved rather than bound at registration time, for the same reason the Stripe
        // options are: a host can add configuration sources after services are registered,
        // and reading the section here would snapshot an empty one.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<AdminOptions>>().Value);

        services
            .AddAuthentication(MeterlyClaims.AuthenticationScheme)
            .AddCookie(MeterlyClaims.AuthenticationScheme, options =>
            {
                options.Cookie.Name = "meterly.auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;

                // ===== SameSite=Lax, and why NOT Strict =====
                //
                // Strict looks like the safer choice and quietly breaks Stripe Checkout.
                //
                // The flow is: your site -> stripe.com -> redirect back to your success
                // URL. That return is a cross-site, top-level GET navigation. Under
                // SameSite=Strict the browser does NOT send the cookie on it, so the
                // customer lands on your success page logged out, having just paid. They
                // see a sign-in form instead of a confirmation, and your support inbox
                // fills with "did my payment work?".
                //
                // Lax sends cookies on top-level GET navigations — exactly the return
                // case — while still withholding them from cross-site POSTs, which is
                // the CSRF vector that matters. So Lax is both the working choice and
                // the secure one here.
                options.Cookie.SameSite = SameSiteMode.Lax;

                options.LoginPath = "/Account/SignIn";
                options.LogoutPath = "/Account/SignOut";

                // A real page, because the default is "/Account/AccessDenied" and a redirect
                // to a page that does not exist turns a 403 into a 404 — which reads as "no
                // such admin area" rather than "you are not allowed in", and sends the next
                // person debugging routing instead of permissions.
                options.AccessDeniedPath = "/Account/AccessDenied";
                options.ExpireTimeSpan = TimeSpan.FromDays(7);
                options.SlidingExpiration = true;

                // ===== 401 for API callers, redirect for browsers =====
                //
                // Cookie auth's default for an unauthenticated request is a 302 to the
                // login page. That is right for a Razor page and wrong for an API: a
                // fetch() to /billing/checkout would receive a 302, follow it, get 200 and
                // a page of HTML, and the client-side code would try to parse a login form
                // as a checkout session. The failure then looks like a JSON parse error
                // somewhere far from the actual cause.
                //
                // So: anything under /billing, or anything that asked for JSON, gets a
                // real 401.
                options.Events.OnRedirectToLogin = context =>
                {
                    if (WantsApiResponse(context.Request))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }

                    context.Response.Redirect(context.RedirectUri);
                    return Task.CompletedTask;
                };

                options.Events.OnRedirectToAccessDenied = context =>
                {
                    if (WantsApiResponse(context.Request))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    }

                    context.Response.Redirect(context.RedirectUri);
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(MeterlyClaims.AdminPolicy, policy => policy
                .RequireAuthenticatedUser()
                .RequireClaim(MeterlyClaims.IsAdmin, "true"));

        return services;
    }

    /// <summary>
    /// Whether this caller wants a status code rather than a redirect to the login page.
    /// </summary>
    /// <remarks>
    /// This used to be "the path starts with /billing, or the caller asked for JSON", and
    /// that was fine until /billing acquired PAGES. The success and cancel pages Stripe
    /// redirects to live under /billing, so a customer whose cookie expired while they
    /// were paying would come back to a bare 401 instead of being asked to sign in again —
    /// which is both baffling and happens at the worst possible moment.
    ///
    /// The rule is now about the caller, not the URL: a browser performing a top-level
    /// navigation sends Accept: text/html,... and wants a redirect. Everything else —
    /// fetch() (Accept: */*), XHR, curl, a client that explicitly asked for JSON — gets a
    /// status code. Keying on what the caller said it can render is both more accurate and
    /// immune to someone adding another page under an API prefix later.
    /// </remarks>
    private static bool WantsApiResponse(HttpRequest request)
    {
        if (request.Headers.Accept.Any(v =>
            v is not null && v.Contains("application/json", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var acceptsHtml = request.Headers.Accept.Any(v =>
            v is not null && v.Contains("text/html", StringComparison.OrdinalIgnoreCase));

        return !acceptsHtml;
    }
}
