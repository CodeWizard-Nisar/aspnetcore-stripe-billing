using Meterly.Core.Catalog;
using Meterly.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Pages;

/// <summary>
/// The pricing page.
/// </summary>
/// <remarks>
/// WHY this reads plans from the database rather than straight from
/// <see cref="PlanCatalog"/>: the page must show what a customer can actually be
/// subscribed to, and a subscription's foreign key points at a Plan row. Reading the
/// catalogue constant directly would let the page advertise a plan that has not been
/// seeded, producing a checkout that fails at the foreign key — the kind of bug that
/// only appears on a fresh environment.
/// </remarks>
public class IndexModel(MeterlyDbContext db) : PageModel
{
    public IReadOnlyList<Plan> MonthlyPlans { get; private set; } = [];

    public IReadOnlyList<Plan> YearlyPlans { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        // AsNoTracking because this is a read-only page. WHY it matters beyond
        // micro-optimisation: tracked entities are kept alive by the change tracker for
        // the whole request, and a page that tracks a few hundred rows it will never save
        // pays for identity resolution and snapshotting it cannot use.
        var plans = await db.Plans
            .AsNoTracking()
            .Where(p => p.IsActive)
            .OrderBy(p => p.DisplayOrder)
            .ToListAsync(cancellationToken);

        // Free has interval None and belongs on both tabs: it is the comparison baseline.
        MonthlyPlans = [.. plans.Where(p =>
            p.Interval is BillingInterval.Monthly or BillingInterval.None)];

        YearlyPlans = [.. plans.Where(p =>
            p.Interval is BillingInterval.Yearly or BillingInterval.None)];
    }
}
