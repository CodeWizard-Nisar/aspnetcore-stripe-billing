using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Jobs.Workers;

/// <summary>
/// Phase 1 placeholder. Proves the worker can reach the database and reports inbox depth.
/// </summary>
/// <remarks>
/// It is replaced in Phase 3 by the inbox drainer and in Phase 4/5 by the dunning and
/// reconciliation workers. What it does is trivial; the SHAPE is not, and the shape is
/// what the later workers copy:
///
///   - resolve a scoped DbContext per iteration, never one for the worker's lifetime
///     (a DbContext held for days accumulates tracked entities until the process dies)
///   - pass the stopping token into every async call, so a deploy drains cleanly instead
///     of being killed mid-transaction
///   - never let an exception escape ExecuteAsync; an unhandled one in a BackgroundService
///     takes down the entire host in .NET 6+, so one bad row would stop dunning for
///     everybody
/// </remarks>
public class HeartbeatWorker(
    IServiceProvider services,
    TimeProvider timeProvider,
    ILogger<HeartbeatWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Meterly worker started.");

        // PeriodicTimer rather than Task.Delay in a loop: it does not drift, and it
        // cancels cleanly rather than leaving a timer callback queued behind a shutdown.
        using var timer = new PeriodicTimer(Interval, timeProvider);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReportInboxDepthAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown, not a failure.
                break;
            }
            catch (Exception ex)
            {
                // Swallow and continue. See the remarks above: an exception escaping here
                // kills the host.
                logger.LogError(ex, "Heartbeat iteration failed; continuing.");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                break;
            }
        }

        logger.LogInformation("Meterly worker stopping.");
    }

    private async Task ReportInboxDepthAsync(CancellationToken cancellationToken)
    {
        // A scope per iteration. The DbContext is disposed with it.
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        var pending = await db.WebhookEvents
            .CountAsync(e => e.Status == WebhookProcessingStatus.Pending, cancellationToken);

        var deadLettered = await db.WebhookEvents
            .CountAsync(e => e.Status == WebhookProcessingStatus.DeadLettered, cancellationToken);

        // Logged at Warning when non-zero: a dead-lettered billing event is, by
        // definition, something a human needs to look at.
        if (deadLettered > 0)
        {
            logger.LogWarning(
                "Webhook inbox: {Pending} pending, {DeadLettered} DEAD-LETTERED.",
                pending,
                deadLettered);
        }
        else
        {
            logger.LogInformation("Webhook inbox: {Pending} pending, 0 dead-lettered.", pending);
        }
    }
}
