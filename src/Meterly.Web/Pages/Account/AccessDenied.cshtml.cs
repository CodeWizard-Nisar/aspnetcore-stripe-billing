using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Meterly.Web.Pages.Account;

/// <summary>
/// Shown when an authenticated user hits a page they are not authorized for.
/// </summary>
/// <remarks>
/// Exists so the cookie handler's AccessDeniedPath points somewhere real. Without it a 403
/// redirects to a nonexistent page and arrives as a 404, which reads as "no such admin area"
/// rather than "you are not allowed in" — and sends the next person debugging routing instead
/// of permissions.
///
/// Anonymous, deliberately: it must render for whoever lands on it, including someone whose
/// cookie expired on the way. Guarding the error page behind the same policy that rejected
/// them is a redirect loop.
/// </remarks>
public class AccessDeniedModel : PageModel;
