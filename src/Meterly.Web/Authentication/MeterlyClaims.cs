using System.Security.Claims;

namespace Meterly.Web.Authentication;

/// <summary>
/// The claims Meterly puts in the auth cookie, and how to read them back.
/// </summary>
/// <remarks>
/// THE RULE THIS TYPE EXISTS TO ENFORCE: the customer performing a billing operation is
/// taken from the signed cookie, never from the request body.
///
/// It is the same lesson as the plan catalogue, applied to identity instead of price. A
/// request body saying <c>{"customerId": "..."}</c> is a claim by the caller about who
/// they are, and an endpoint that believes it lets anyone subscribe anyone — or, more
/// profitably for the attacker, lets them attach their own subscription to someone else's
/// Stripe customer. The cookie is different in kind: it is signed and encrypted by the
/// server, so its contents are something the server said, not something the caller said.
///
/// Hence there is no customerId in <c>CheckoutRequest</c>, and no overload of these
/// helpers that takes one. The unsafe version of this code is not merely discouraged, it
/// is absent.
/// </remarks>
public static class MeterlyClaims
{
    /// <summary>
    /// The Meterly customer id. Namespaced so it cannot collide with a claim issued by
    /// some other authentication handler added later.
    /// </summary>
    public const string CustomerId = "meterly:customer_id";

    /// <summary>
    /// Present and "true" when the signed-in user is an administrator.
    /// </summary>
    /// <remarks>
    /// THE SAME RULE AS CustomerId, and it matters more here: this is established by the
    /// SERVER at sign-in, from configuration, and written into an encrypted, signed cookie.
    /// It is not read from a header, a query string or a body, and there is no helper here
    /// that would let it be. A claim the caller can influence is not an authorization check,
    /// it is a suggestion.
    /// </remarks>
    public const string IsAdmin = "meterly:is_admin";

    public const string AuthenticationScheme = "Meterly.Cookie";

    /// <summary>The authorization policy guarding the admin area.</summary>
    public const string AdminPolicy = "Meterly.Admin";

    /// <summary>
    /// Reads the signed-in customer's id, or null if there is no valid one.
    /// </summary>
    /// <remarks>
    /// WHY this returns null rather than throwing on a malformed claim: the cookie is
    /// encrypted and signed, so a malformed value means either a key rotation, a cookie
    /// from an older version of the app, or tampering that failed. In all three cases the
    /// right answer is "you are not signed in", not a 500. A billing endpoint that throws
    /// on a stale cookie pages someone at 3am for a user who needed to log in again.
    /// </remarks>
    public static Guid? GetCustomerId(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var raw = principal.FindFirstValue(CustomerId);

        return Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;
    }

    public static string? GetEmail(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Email);

    /// <summary>Whether this principal carries the admin claim.</summary>
    /// <remarks>
    /// Used for RENDERING — showing the admin link in the navigation — never as the
    /// authorization check itself. The check is the policy on the page. A UI that hides a
    /// link is a convenience; a page that is not guarded is reachable by typing the URL.
    /// </remarks>
    public static bool IsAdministrator(this ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        return principal.Identity?.IsAuthenticated == true
            && string.Equals(principal.FindFirstValue(IsAdmin), "true", StringComparison.Ordinal);
    }
}
