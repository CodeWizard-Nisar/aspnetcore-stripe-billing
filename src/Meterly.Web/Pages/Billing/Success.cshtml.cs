using Meterly.Core.Checkout;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Pages.Billing;

/// <summary>
/// Where Stripe sends the customer after they complete the payment form.
/// </summary>
/// <remarks>
/// THIS PAGE GRANTS NOTHING, AND THAT IS THE WHOLE POINT.
///
/// It is the single most commonly got-wrong piece of a Stripe integration. The obvious
/// implementation reads the session id from the query string, marks the subscription
/// active and lets the customer in. Three separate things are wrong with it.
///
/// First, the URL is entirely under the customer's control. Nothing stops anyone typing
/// /billing/success?attempt=... into the address bar; it is a GET with no secret in it.
/// Any code that grants access here is an authorisation bypass with a very short exploit.
///
/// Second, even a completely honest redirect does not mean the money arrived. Reaching
/// this page means Stripe accepted the payment DETAILS. Card payments usually settle in
/// the same breath, but delayed-notification methods settle in days, and a card can still
/// fail after the session completes. "Stripe took the form" and "the customer paid" are
/// different events, sometimes separated by a weekend.
///
/// Third, the customer may never arrive at all. They can pay and immediately close the
/// tab, lose signal in a lift, or have the redirect eaten by a corporate proxy. An
/// integration that fulfils on redirect simply never fulfils for those people — and they
/// have been charged. The webhook arrives regardless of what their browser does, which is
/// exactly why it, and not this page, is the authority.
///
/// So this page reads state and renders it. Phase 3's webhook handler is what writes it.
/// Until Phase 3 exists, this page will honestly say "confirming" forever, and that is
/// the correct behaviour for a system that has not yet been told the payment cleared.
/// </remarks>
[Authorize]
public class SuccessModel(MeterlyDbContext db) : PageModel
{
    public CheckoutAttempt? Attempt { get; private set; }

    /// <summary>True when the attempt id in the URL is not this customer's.</summary>
    public bool AttemptNotFound { get; private set; }

    public async Task OnGetAsync(Guid? attempt, CancellationToken cancellationToken)
    {
        var customerId = User.GetCustomerId();

        if (customerId is null || attempt is null)
        {
            AttemptNotFound = true;
            return;
        }

        // Scoped to the signed-in customer, not just the id from the URL.
        //
        // WHY, when the page shows nothing secret: attempt ids are sequential-ish (GUID v7
        // is timestamp-prefixed), so an unscoped lookup would let anyone with an account
        // walk other people's checkout history and learn which plans they shop for and
        // when they failed to pay. Filtering by owner costs one predicate; omitting it is
        // the kind of enumeration bug that is found by someone else.
        Attempt = await db.CheckoutAttempts
            .AsNoTracking()
            .FirstOrDefaultAsync(
                a => a.Id == attempt.Value && a.CustomerId == customerId.Value,
                cancellationToken);

        AttemptNotFound = Attempt is null;

        // NOTE what is deliberately absent: the session_id Stripe appended to this URL is
        // not read, not looked up and not trusted. Retrieving the session from Stripe here
        // would at least be authentic — but it would add a provider round-trip to the one
        // path the customer is watching, and it still could not prove the payment cleared.
        // It is the webhook's job, and doing it in two places means two sources of truth.
    }
}
