using Meterly.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Infrastructure.Persistence;

/// <summary>
/// Makes the Plans table match <see cref="PlanCatalog.Definitions"/>.
/// </summary>
/// <remarks>
/// WHY this is code rather than EF Core's HasData seeding: HasData bakes the seed into a
/// migration with fixed primary keys, so changing a price means writing a migration, and
/// the keys have to be hard-coded GUIDs. Plans change more often than schema does. A
/// startup reconciliation keeps the two in step without a migration per price change.
///
/// WHY it only inserts missing rows and never deletes: a Plan row that a historical
/// subscription or invoice points at must survive being withdrawn from sale. Withdrawing
/// is Deactivate(), not DELETE — see Plan.IsActive.
/// </remarks>
public static class PlanSeeder
{
    public static async Task SeedAsync(MeterlyDbContext db, CancellationToken ct = default)
    {
        var existing = await db.Plans
            .Select(p => new { p.Key, p.Interval })
            .ToListAsync(ct);

        var existingKeys = existing
            .Select(e => (e.Key, e.Interval))
            .ToHashSet();

        var missing = PlanCatalog.Definitions
            .Where(d => !existingKeys.Contains((d.Key, d.Interval)))
            .Select(d => d.ToPlan())
            .ToList();

        if (missing.Count == 0)
        {
            return;
        }

        db.Plans.AddRange(missing);
        await db.SaveChangesAsync(ct);
    }
}
