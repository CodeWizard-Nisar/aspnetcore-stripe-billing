using Meterly.Core.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Meterly.Infrastructure.Persistence;

/// <summary>
/// Stamps CreatedAt/UpdatedAt on every entity as it is saved.
/// </summary>
/// <remarks>
/// WHY an interceptor rather than setting the timestamps in each entity's methods: it
/// cannot be forgotten. Any new entity, any new code path, any bulk import — all of them
/// get stamped, because the rule lives at the boundary every write must cross.
///
/// WHY it takes a TimeProvider instead of calling DateTimeOffset.UtcNow: Phase 4 runs
/// trials and renewals under a Stripe Test Clock, where business time is months ahead of
/// wall-clock time. Anything that reads the ambient clock cannot be fast-forwarded, and
/// a test that needs 14 days to pass is a test nobody runs. Injecting the clock is what
/// makes "simulate a trial ending" a method call rather than a fortnight.
/// </remarks>
public sealed class TimestampInterceptor(TimeProvider timeProvider) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        Stamp(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Stamp(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Stamp(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();

        foreach (var entry in context.ChangeTracker.Entries<Entity>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.Touch(now);
            }
        }
    }
}
