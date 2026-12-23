using Meterly.Billing.Webhooks;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Meterly.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meterly.Tests.Billing;

/// <summary>
/// A handler the test steers and inspects.
/// </summary>
/// <remarks>
/// <see cref="Observe"/> is the interesting member. It runs INSIDE HandleAsync, which is the
/// only moment the row is visible in its claimed state — by the time the drain returns, the
/// outcome has already overwritten Status and the claim is unobservable. Testing the claim at
/// all depends on having a hook that runs while it is in force.
/// </remarks>
public sealed class FakeWebhookEventHandler(string eventType) : IWebhookEventHandler
{
    public IReadOnlyCollection<string> EventTypes { get; } = [eventType];

    /// <summary>Stripe event ids this handler was given, in order.</summary>
    public List<string> Handled { get; } = [];

    /// <summary>Runs inside HandleAsync, before anything else. For inspecting the claim.</summary>
    public Action<WebhookEvent>? Observe { get; set; }

    /// <summary>Thrown from HandleAsync when set, to drive the failure ladder.</summary>
    public Exception? ThrowOnHandle { get; set; }

    /// <summary>Overrides the result. Defaults to Applied with no related object id.</summary>
    public Func<WebhookEvent, WebhookHandlerResult>? OnHandle { get; set; }

    public Task<WebhookHandlerResult> HandleAsync(
        WebhookEvent inboxEvent,
        CancellationToken cancellationToken)
    {
        Handled.Add(inboxEvent.StripeEventId);
        Observe?.Invoke(inboxEvent);

        if (ThrowOnHandle is not null)
        {
            throw ThrowOnHandle;
        }

        return Task.FromResult(OnHandle?.Invoke(inboxEvent) ?? WebhookHandlerResult.Applied());
    }
}

/// <summary>
/// Wires a real <see cref="WebhookProcessor"/> over real SQLite with a clock the test controls.
/// </summary>
/// <remarks>
/// Deliberately builds its own container rather than booting the web application: the processor
/// never runs in the web process (it lives in Meterly.Jobs, for the reasons on
/// WebhookInboxWorker), so going through WebApplicationFactory would be testing it in a host it
/// does not inhabit.
///
/// The database is SQLite rather than the EF in-memory provider for the same reason as step 2
/// — the claim is a status-guarded UPDATE whose whole value is its row count, and a provider
/// that does not execute UPDATEs cannot report one. ExecuteUpdateAsync is not even supported
/// there.
/// </remarks>
public sealed class WebhookProcessorHarness : IDisposable
{
    private readonly SqliteDatabase _database = new();
    private readonly ServiceProvider _provider;

    public WebhookProcessorHarness(
        WebhookRetryPolicy? retryPolicy = null,
        params IWebhookEventHandler[] handlers)
    {
        var services = new ServiceCollection();

        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddDbContext<MeterlyDbContext>(options => options
            .UseSqlite(_database.Connection)
            .ReplaceService<IModelCustomizer, SqliteModelCustomizer>());
        services.AddSingleton(retryPolicy ?? new WebhookRetryPolicy());

        foreach (var handler in handlers)
        {
            // Registered as the INTERFACE: the registry asks for IEnumerable<IWebhookEventHandler>,
            // and registering the concrete type instead resolves to an empty sequence, which
            // presents as "every event skipped" rather than as a wiring error.
            services.AddSingleton<IWebhookEventHandler>(handler);
        }

        services.AddScoped<WebhookEventHandlerRegistry>();
        services.AddSingleton<WebhookProcessor>();

        _provider = services.BuildServiceProvider();
    }

    public FixedTimeProvider Clock { get; } = FixedTimeProvider.AtDefault();

    public WebhookProcessor Processor => _provider.GetRequiredService<WebhookProcessor>();

    public DateTimeOffset Now
    {
        get => Clock.Now;
        set => Clock.Now = value;
    }

    public static WebhookEvent Event(
        string stripeEventId,
        string eventType = "invoice.paid",
        DateTimeOffset? createdAt = null,
        bool liveMode = false) =>
        new(
            stripeEventId,
            eventType,
            $$"""{ "id": "{{stripeEventId}}", "type": "{{eventType}}" }""",
            eventCreatedAt: createdAt ?? FixedTimeProvider.DefaultNow.AddMinutes(-1),
            receivedAt: FixedTimeProvider.DefaultNow,
            apiVersion: "2025-11-17.clover",
            isLiveMode: liveMode);

    public async Task SeedAsync(params WebhookEvent[] events)
    {
        await using var context = CreateContext();

        context.WebhookEvents.AddRange(events);

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Reads a row back, untracked, so a test sees what is actually stored.</summary>
    public async Task<WebhookEvent> GetAsync(string stripeEventId)
    {
        await using var context = CreateContext();

        return await context.WebhookEvents
            .AsNoTracking()
            .SingleAsync(e => e.StripeEventId == stripeEventId, TestContext.Current.CancellationToken);
    }

    public async Task<List<WebhookEvent>> AllAsync()
    {
        await using var context = CreateContext();

        return await context.WebhookEvents
            .AsNoTracking()
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The human half of dead-lettering: put a given-up-on row back in the queue.</summary>
    public async Task RequeueAsync(string stripeEventId)
    {
        await using var context = CreateContext();

        var row = await context.WebhookEvents
            .SingleAsync(e => e.StripeEventId == stripeEventId, TestContext.Current.CancellationToken);

        row.Requeue();

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Forces a row into Processing as though a worker had claimed it and died.</summary>
    public async Task MarkStuckAsync(string stripeEventId, DateTimeOffset claimedAt, int attemptCount = 1)
    {
        await using var context = CreateContext();

        await context.WebhookEvents
            .Where(e => e.StripeEventId == stripeEventId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(e => e.Status, WebhookProcessingStatus.Processing)
                    .SetProperty(e => e.AttemptCount, attemptCount)
                    .SetProperty(e => e.LastAttemptAt, (DateTimeOffset?)claimedAt),
                TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A context for the test's own reads and writes, built outside the container.
    /// </summary>
    /// <remarks>
    /// Not resolved from the provider on purpose. The container's context is scoped, so taking
    /// one would mean owning a scope per call and disposing it correctly; and a test that reads
    /// through the same change tracker the processor just wrote through can see tracked
    /// in-memory state rather than what is actually in the database. Same connection, separate
    /// unit of work — which is also what a second worker would be.
    /// </remarks>
    private MeterlyDbContext CreateContext() => _database.CreateContext();

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }
}
