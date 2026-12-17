using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Meterly.Core.Customers;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Pages.Account;

/// <summary>
/// Development sign-in: type an email, get a cookie.
/// </summary>
/// <remarks>
/// THERE IS NO PASSWORD. This is a deliberate, loudly-labelled shortcut for a test-mode
/// reference project, and the page says so on screen. Its entire job is to put a
/// server-established customer identity on the request so the billing endpoints have
/// something trustworthy to read.
///
/// Note the one thing it does NOT shortcut: the customer id still comes from the database,
/// and the cookie is still signed and encrypted by the server. The billing code downstream
/// cannot tell this apart from a real login, which is the point — the lesson about never
/// trusting the request body stays intact even though the login itself is fake.
/// </remarks>
public class SignInModel(MeterlyDbContext db) : PageModel
{
    [BindProperty]
    [Required(ErrorMessage = "An email address is required.")]
    [EmailAddress(ErrorMessage = "That does not look like an email address.")]
    public string Email { get; set; } = string.Empty;

    public string? ReturnUrl { get; set; }

    public void OnGet(string? returnUrl = null) => ReturnUrl = returnUrl;

    public async Task<IActionResult> OnPostAsync(string? returnUrl, CancellationToken cancellationToken)
    {
        ReturnUrl = returnUrl;

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var normalised = Email.Trim().ToLowerInvariant();

        var customer = await db.Customers
            .FirstOrDefaultAsync(c => c.Email == normalised, cancellationToken);

        if (customer is null)
        {
            // Sign-up and sign-in are the same action here. In a real product these are
            // very different operations with very different fraud characteristics.
            customer = new Customer(normalised, normalised);
            db.Customers.Add(customer);
            await db.SaveChangesAsync(cancellationToken);
        }

        var identity = new ClaimsIdentity(
            [
                // The claim billing reads. Everything else is for display.
                new Claim(MeterlyClaims.CustomerId, customer.Id.ToString()),
                new Claim(ClaimTypes.Email, customer.Email),
                new Claim(ClaimTypes.Name, customer.DisplayName),
            ],
            MeterlyClaims.AuthenticationScheme);

        await HttpContext.SignInAsync(
            MeterlyClaims.AuthenticationScheme,
            new ClaimsPrincipal(identity));

        // WHY IsLocalUrl matters even on a toy sign-in page: without it, returnUrl is an
        // open redirect — a link to
        // /Account/SignIn?returnUrl=https://evil.example/login sends the customer
        // somewhere hostile immediately after authenticating, which is a credible
        // phishing setup precisely because the first hop is your genuine domain.
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToPage("/Index");
    }
}
