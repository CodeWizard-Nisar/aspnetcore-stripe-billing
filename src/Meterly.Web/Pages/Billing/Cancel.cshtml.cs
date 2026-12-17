using Meterly.Core.Checkout;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Pages.Billing;

/// <summary>
/// Where Stripe sends the customer if they back out of the payment form.
/// </summary>
/// <remarks>
/// Like the success page, this writes nothing — and the temptation here is the mirror
/// image: marking the attempt Failed or Expired because the customer appears to have
/// given up. It is just as wrong, for the same reason. Reaching this page means the
/// customer's BROWSER came back; it does not mean the Checkout Session is dead. They can
/// press back and complete it, or have two tabs open and pay in the other one. A row
/// marked Failed while a live session can still take money is a row that will contradict
/// the webhook.
///
/// So the session is left to resolve itself: either it completes, or Stripe expires it
/// after 24 hours and says so with checkout.session.expired. Both of those arrive as
/// events, which means both are facts rather than inferences from a redirect.
/// </remarks>
[Authorize]
public class CancelModel(MeterlyDbContext db) : PageModel
{
    public CheckoutAttempt? Attempt { get; private set; }

    public async Task OnGetAsync(Guid? attempt, CancellationToken cancellationToken)
    {
        var customerId = User.GetCustomerId();

        if (customerId is null || attempt is null)
        {
            return;
        }

        // Same ownership predicate as the success page, for the same enumeration reason.
        Attempt = await db.CheckoutAttempts
            .AsNoTracking()
            .FirstOrDefaultAsync(
                a => a.Id == attempt.Value && a.CustomerId == customerId.Value,
                cancellationToken);
    }
}
