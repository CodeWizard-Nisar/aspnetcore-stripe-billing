using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Meterly.Web.Pages.Account;

public class SignOutModel : PageModel
{
    /// <summary>
    /// Sign-out is POST-only.
    /// </summary>
    /// <remarks>
    /// WHY not a GET link, which is what everyone writes first: a GET that changes state
    /// can be triggered by anything that loads a URL — an &lt;img src="/Account/SignOut"&gt;
    /// in an email, a prefetching browser, a link scanner in a corporate mail gateway.
    /// The result is users being mysteriously logged out mid-task. The same reasoning is
    /// why every billing operation in this project is a POST.
    /// </remarks>
    public async Task<IActionResult> OnPostAsync()
    {
        await HttpContext.SignOutAsync(MeterlyClaims.AuthenticationScheme);

        return RedirectToPage("/Index");
    }

    public IActionResult OnGet() => RedirectToPage("/Index");
}
