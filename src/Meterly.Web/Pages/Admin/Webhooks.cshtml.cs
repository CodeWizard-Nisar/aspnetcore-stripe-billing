using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Pages.Admin;

/// <summary>
/// The webhook inbox, for a human.
/// </summary>
/// <remarks>
/// WHY THIS PAGE IS THE POINT OF THE INBOX and not a nice-to-have: a dead-lettered row with
/// no screen to show it on is the same as a lost event. Everything Phase 3 built — keeping
/// the raw payload, counting attempts, recording the last error, marking a row terminal
/// instead of discarding it — only pays off if somebody can see the result and act on it.
/// Until this page existed, recovering one event needed SQL against production.
///
/// THIS IS THE MOST SENSITIVE PAGE IN THE APPLICATION, which is why the authorization is a
/// policy rather than a check in the handler. Each row is a verbatim Stripe payload: customer
/// emails, amounts, subscription and customer ids, for EVERY customer. Leaking one customer's
/// billing page exposes one customer; leaking this exposes all of them, plus enough
/// information to impersonate the integration. The list below therefore does not render the
/// payload at all — see the remarks on <see cref="WebhookRow"/>.
/// </remarks>
[Authorize(Policy = MeterlyClaims.AdminPolicy)]
public class WebhooksModel(MeterlyDbContext db, TimeProvider timeProvider, ILogger<WebhooksModel> logger)
    : PageModel
{
    /// <summary>
    /// Rows per page.
    /// </summary>
    /// <remarks>
    /// Bounded because the inbox is append-only and grows forever. An unpaged admin list is
    /// fine for a week and then becomes the slowest query in the system, on the one page
    /// somebody opens when they are already having a bad day.
    /// </remarks>
    public const int PageSize = 50;

    [BindProperty(SupportsGet = true)]
    public WebhookProcessingStatus? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? EventType { get; set; }

    /// <summary>
    /// The 1-based page number.
    /// </summary>
    /// <remarks>
    /// Named PageNumber, not Page, with the query-string name pinned explicitly. A property
    /// called Page on a PageModel hides the inherited Page() method that every handler returns
    /// — the compiler catches it as CS0108, which is the good outcome; the bad one is adding
    /// `new` to silence it and then finding `return Page();` no longer compiles for reasons
    /// that look unrelated.
    /// </remarks>
    [BindProperty(SupportsGet = true, Name = "page")]
    public int PageNumber { get; set; } = 1;

    public IReadOnlyList<WebhookRow> Rows { get; private set; } = [];

    public IReadOnlyDictionary<WebhookProcessingStatus, int> Counts { get; private set; } =
        new Dictionary<WebhookProcessingStatus, int>();

    public int TotalMatching { get; private set; }

    public bool HasNextPage => PageNumber * PageSize < TotalMatching;

    public bool HasPreviousPage => PageNumber > 1;

    public string? Notice { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
    }

    /// <summary>
    /// Returns a terminal row to the queue.
    /// </summary>
    /// <remarks>
    /// A POST, never a GET link. A GET that changes state is fired by mail scanners, link
    /// previews and browser prefetchers — so a dead-lettered event would be requeued by
    /// somebody hovering over a row. Razor Pages validates the antiforgery token on POST by
    /// default, which is the other half: without it, any page on the internet could submit
    /// this form using an admin's cookie.
    ///
    /// WHAT IT DOES NOT DO IS PROCESS THE EVENT. It sets the status back to Pending and
    /// returns; the worker picks it up within five seconds. Running the handler inline here
    /// would undo the separation the whole of Phase 3 is built on — a slow or failing handler
    /// would hang an admin's browser request, and the retry bookkeeping would have two owners.
    /// </remarks>
    public async Task<IActionResult> OnPostRequeueAsync(Guid id, CancellationToken cancellationToken)
    {
        // STATUS-GUARDED, AND ATOMIC, for the same reason the processor's claim is. Loading
        // the row, checking its status and then saving leaves a window in which the worker
        // claims it — and the save would then overwrite Processing with Pending, so the event
        // runs twice concurrently: once in the worker that still holds the claim, and once in
        // whichever worker picks up the row this page just freed.
        //
        // Only terminal-and-not-applied rows qualify:
        //
        //   DeadLettered — out of attempts. The case this button exists for.
        //   Skipped      — deliberately not applied. Requeueable because the reason may have
        //                  been fixed: a handler added, a price configured.
        //
        // Processed is excluded. Re-applying an event that already succeeded is occasionally
        // wanted and is never a thing to offer behind a one-click button, because the handler
        // contract only promises idempotency for the snapshot it applies — not for whatever a
        // future handler does.
        var requeued = await db.WebhookEvents
            .Where(e => e.Id == id
                && (e.Status == WebhookProcessingStatus.DeadLettered
                    || e.Status == WebhookProcessingStatus.Skipped))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(e => e.Status, WebhookProcessingStatus.Pending)
                    .SetProperty(e => e.ProcessedAt, (DateTimeOffset?)null)
                    .SetProperty(e => e.NextAttemptAt, (DateTimeOffset?)null),
                cancellationToken);

        if (requeued == 0)
        {
            // Not an error page. The row exists and is in a state this button does not act
            // on — most often because somebody else requeued it a moment ago, or the worker
            // is mid-flight. Saying so is more useful than a 404 or a stack trace.
            logger.LogInformation(
                "Requeue of webhook event {WebhookEventId} changed nothing; it is not in a " +
                "requeueable state.",
                id);

            Notice = "That event is not in a state that can be requeued. It may have been " +
                     "requeued already, or a worker may be processing it now.";
        }
        else
        {
            // Logged at Warning, deliberately: this is a human overriding the system's own
            // decision to give up. It is exactly the kind of action somebody will want to
            // account for afterwards, and the admin cookie is the only record of who did it.
            logger.LogWarning(
                "Webhook event {WebhookEventId} was requeued by {AdminEmail} at {RequeuedAt}. " +
                "The attempt count is NOT reset, so it gets one further attempt before " +
                "dead-lettering again.",
                id,
                User.GetEmail(),
                timeProvider.GetUtcNow());

            Notice = "Requeued. The worker will pick it up within a few seconds. The attempt " +
                     "count is not reset, so it gets one more attempt.";
        }

        await LoadAsync(cancellationToken);

        return Page();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        // Clamped rather than validated. A page number out of range is a bookmark or a
        // hand-edited URL, and an error page for it helps nobody.
        PageNumber = Math.Max(1, PageNumber);

        var query = db.WebhookEvents.AsNoTracking();

        if (Status is { } status)
        {
            query = query.Where(e => e.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(EventType))
        {
            var eventType = EventType.Trim();
            query = query.Where(e => e.EventType == eventType);
        }

        TotalMatching = await query.CountAsync(cancellationToken);

        // Newest first, by RECEIVED time rather than created time. The admin question is
        // "what just happened", and a redelivery of an old event is news even though its
        // `created` timestamp is not. The processor orders the other way round, by created
        // time, because its question is "what order should these be applied in" — two
        // different questions deserving two different sorts.
        Rows =
        [
            .. await query
                .OrderByDescending(e => e.ReceivedAt)
                .ThenByDescending(e => e.Id)
                .Skip((PageNumber - 1) * PageSize)
                .Take(PageSize)
                .Select(e => new WebhookRow(
                    e.Id,
                    e.StripeEventId,
                    e.EventType,
                    e.Status,
                    e.AttemptCount,
                    e.EventCreatedAt,
                    e.ReceivedAt,
                    e.ProcessedAt,
                    e.NextAttemptAt,
                    e.LastError,
                    e.RelatedObjectId,
                    e.ApiVersion,
                    e.IsLiveMode))
                .ToListAsync(cancellationToken),
        ];

        Counts = await db.WebhookEvents
            .AsNoTracking()
            .GroupBy(e => e.Status)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
    }
}

/// <summary>
/// One row of the admin list.
/// </summary>
/// <remarks>
/// A PROJECTION, NOT THE ENTITY, and the field it leaves out is the reason. WebhookEvent
/// carries Payload — the verbatim Stripe event, with the customer's email, the amount, and
/// every provider id in it. Selecting the entity would pull that column for fifty rows on
/// every page load and put it one careless `@row.Payload` away from being rendered.
///
/// Projecting instead means the payload is not in memory, not in the SQL, and not reachable
/// from the view. Reading it is a deliberate act — a query, or a detail page that does not
/// exist yet — rather than something the page does by default.
/// </remarks>
public sealed record WebhookRow(
    Guid Id,
    string StripeEventId,
    string EventType,
    WebhookProcessingStatus Status,
    int AttemptCount,
    DateTimeOffset EventCreatedAt,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? ProcessedAt,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    string? RelatedObjectId,
    string? ApiVersion,
    bool IsLiveMode)
{
    public bool CanRequeue => Status
        is WebhookProcessingStatus.DeadLettered
        or WebhookProcessingStatus.Skipped;

    public string StatusCssClass => Status switch
    {
        WebhookProcessingStatus.Processed => "bg-success",
        WebhookProcessingStatus.Skipped => "bg-secondary",
        WebhookProcessingStatus.Pending => "bg-warning text-dark",
        WebhookProcessingStatus.Processing => "bg-info text-dark",
        WebhookProcessingStatus.DeadLettered => "bg-danger",
        _ => "bg-light text-dark",
    };
}
