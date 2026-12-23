using Meterly.Billing.Webhooks;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Jobs.Workers;

/// <summary>
/// Drains the webhook inbox on an interval, and reclaims rows abandoned by dead workers.
/// </summary>
/// <remarks>
/// Replaces Phase 1's HeartbeatWorker, keeping its shape — a scope per iteration, the stopping
/// token passed into everything, and no exception ever allowed to escape ExecuteAsync, because
/// an unhandled one in a BackgroundService takes down the whole host and one bad row would
/// stop billing for everybody.
///
/// WHY THIS IS A SEPARATE PROCESS from Meterly.Web, restated because step 3 is where it starts
/// to matter: the webhook endpoint's entire value is that it answers fast and unconditionally.
/// Run the drain inside the web app and it competes with request threads for the thread pool —
/// so the slow work would be contending with the fast response that exists specifically to not
/// wait for slow work. It would also scale with the web tier, meaning three web instances is
/// three drains racing each other. They would race correctly, because the claim is atomic, but
/// the contention is pointless.
///
/// WHAT IS DELIBERATELY NOT HERE: a queue, a broker, a scheduler. Polling a table every few
/// seconds is unfashionable and completely adequate at this volume. The thing a broker would
/// add is lower latency; what it would cost is another system to run, monitor and keep
/// consistent with the database that already holds the events. Phase 6's docs make that
/// trade-off explicit rather than pretending it was not made.
/// </remarks>
public class WebhookInboxWorker(
    IServiceProvider services,
    WebhookProcessor processor,
    TimeProvider timeProvider,
    ILogger<WebhookInboxWorker> logger) : BackgroundService
{
    /// <summary>
    /// How often to look for work.
    /// </summary>
    /// <remarks>
    /// Five seconds is a latency choice, not a throughput one: a batch is drained in one pass,
    /// so this only governs how long the FIRST event of a quiet period waits. Short enough
    /// that a developer watching `stripe listen` sees things happen, long enough that an idle
    /// deployment is not running twenty thousand empty queries an hour.
    /// </remarks>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often to sweep for stalled rows, as a multiple of <see cref="Interval"/>.
    /// </summary>
    /// <remarks>
    /// Rarer than the drain because its cause is rare — a worker has to actually die for it to
    /// find anything — and because nothing it finds is urgent to the minute. A row stuck in
    /// Processing has already been stuck for the stall timeout; another thirty seconds changes
    /// nothing.
    /// </remarks>
    private const int ReapEveryNTicks = 6;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStartup();

        using var timer = new PeriodicTimer(Interval, timeProvider);

        var tick = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Reap BEFORE draining, so anything reclaimed this tick is eligible for the
                // drain that follows it rather than waiting another interval.
                if (tick % ReapEveryNTicks == 0)
                {
                    await processor.ReclaimStalledAsync(cancellationToken: stoppingToken);
                }

                var summary = await processor.DrainAsync(cancellationToken: stoppingToken);

                if (summary.DidWork)
                {
                    logger.LogInformation(
                        "Inbox drain: {Considered} considered, {Processed} processed, " +
                        "{Skipped} skipped, {Retrying} retrying, {DeadLettered} dead-lettered, " +
                        "{LostRace} claimed elsewhere, {Abandoned} abandoned.",
                        summary.Considered,
                        summary.Processed,
                        summary.Skipped,
                        summary.Retrying,
                        summary.DeadLettered,
                        summary.LostRace,
                        summary.Abandoned);
                }

                if (tick % ReapEveryNTicks == 0)
                {
                    await ReportDepthAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Swallowed and the loop continues. An iteration that fails wholesale — the
                // database is unreachable, say — must not kill the host, because the host
                // coming back is the only thing that will drain the inbox once the database
                // returns.
                logger.LogError(ex, "Inbox drain iteration failed; continuing.");
            }

            tick++;

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                break;
            }
        }

        logger.LogInformation("Webhook inbox worker stopping.");
    }

    private void LogStartup()
    {
        using var scope = services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<WebhookEventHandlerRegistry>();

        var handled = registry.HandledEventTypes;

        if (handled.Count == 0)
        {
            // Warning, because a worker that can apply nothing looks healthy in every other
            // respect: it starts, it polls, it reports, and every event it touches is Skipped.
            // Expected while phase 3 is only the machinery; alarming after step 4.
            logger.LogWarning(
                "Webhook inbox worker started with NO event handlers registered. Every event " +
                "will be recorded as Skipped.");

            return;
        }

        logger.LogInformation(
            "Webhook inbox worker started. Handling {Count} event type(s): {EventTypes}.",
            handled.Count,
            string.Join(", ", handled.Order(StringComparer.Ordinal)));
    }

    /// <summary>Reports inbox depth, carried over from the Phase 1 heartbeat.</summary>
    private async Task ReportDepthAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        var deadLettered = await db.WebhookEvents
            .CountAsync(e => e.Status == WebhookProcessingStatus.DeadLettered, cancellationToken);

        if (deadLettered == 0)
        {
            return;
        }

        // Only logged when there is something to say. A line stating "0 dead-lettered" every
        // thirty seconds is how a log stops being read.
        logger.LogWarning(
            "Webhook inbox holds {DeadLettered} DEAD-LETTERED event(s) awaiting a human.",
            deadLettered);
    }
}
