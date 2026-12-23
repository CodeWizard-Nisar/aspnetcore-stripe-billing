using Meterly.Billing.Catalog;
using Meterly.Billing.Webhooks;
using Meterly.Billing.Webhooks.Handlers;
using Meterly.Core.Catalog;
using Meterly.Core.Checkout;
using Meterly.Core.Customers;
using Meterly.Core.Integration;
using Meterly.Core.Subscriptions;
using Meterly.Infrastructure.Persistence;
using Meterly.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meterly.Tests.Billing;

/// <summary>
/// The real handlers, the real processor, a real relational database, a clock the test owns.
/// </summary>
/// <remarks>
/// WHY THESE TESTS GO THROUGH THE PROCESSOR instead of calling HandleAsync directly: calling
/// the handler proves the handler. Draining the inbox proves the handler IS REGISTERED, that
/// the registry routes the event type to it, that the result is recorded on the row, and that
/// a thrown exception becomes a retry rather than a crash. Three of those four have been real
/// bugs in this project already, and none of them are visible from a direct call.
///
/// The one thing deliberately NOT faked is the payload. These tests feed the handlers JSON
/// shaped like Stripe's, parsed by Stripe's own SDK.
/// </remarks>
public sealed class HandlerHarness : IDisposable
{
    private readonly SqliteDatabase _database = new();
    private readonly ServiceProvider _provider;

    public HandlerHarness()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(Clock);

        services.AddDbContext<MeterlyDbContext>(options => options
            .UseSqlite(_database.Connection)
            .ReplaceService<IModelCustomizer, SqliteModelCustomizer>());

        // The price mapping the handlers walk backwards. Scale is configured too, so the
        // upgrade path has somewhere to go.
        services.AddSingleton(new PlanCatalogue
        {
            Prices =
            {
                ["pro-monthly"] = StripePayloads.ProMonthlyPriceId,
                ["scale-monthly"] = StripePayloads.ScaleMonthlyPriceId,
            },
        });

        services.AddSingleton(new WebhookRetryPolicy());
        services.AddScoped<WebhookEventHandlerRegistry>();
        services.AddScoped<IWebhookEventHandler, CheckoutSessionCompletedHandler>();
        services.AddScoped<IWebhookEventHandler, CheckoutSessionExpiredHandler>();
        services.AddScoped<IWebhookEventHandler, SubscriptionLifecycleHandler>();
        services.AddSingleton<WebhookProcessor>();

        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public FixedTimeProvider Clock { get; } = FixedTimeProvider.AtDefault();

    public DateTimeOffset Now => Clock.Now;

    public WebhookProcessor Processor => _provider.GetRequiredService<WebhookProcessor>();

    /// <summary>Seeds the plan rows the handlers resolve against.</summary>
    public async Task SeedPlansAsync()
    {
        await using var db = _database.CreateContext();

        await PlanSeeder.SeedAsync(db, TestContext.Current.CancellationToken);
    }

    public async Task<Customer> SeedCustomerAsync(string? stripeCustomerId = null)
    {
        await using var db = _database.CreateContext();

        var customer = new Customer("dev@example.com", "Dev");

        if (stripeCustomerId is not null)
        {
            customer.LinkToProvider(stripeCustomerId);
        }

        db.Customers.Add(customer);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        return customer;
    }

    public async Task<CheckoutAttempt> SeedAttemptAsync(
        Customer customer,
        string planKey = "pro-monthly",
        string priceId = StripePayloads.ProMonthlyPriceId,
        Action<CheckoutAttempt>? configure = null)
    {
        await using var db = _database.CreateContext();

        // Attached rather than re-created, so the attempt points at the customer row that is
        // already in the database instead of inserting a second one.
        db.Attach(customer);

        var attempt = new CheckoutAttempt(customer, planKey, priceId);
        configure?.Invoke(attempt);

        db.CheckoutAttempts.Add(attempt);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        return attempt;
    }

    /// <summary>Puts a verified delivery in the inbox, exactly as the endpoint would.</summary>
    public async Task EnqueueAsync(string stripeEventId, string eventType, string payload, DateTimeOffset? createdAt = null)
    {
        await using var db = _database.CreateContext();

        db.WebhookEvents.Add(new WebhookEvent(
            stripeEventId: stripeEventId,
            eventType: eventType,
            payload: payload,
            eventCreatedAt: createdAt ?? Now,
            receivedAt: Now,
            apiVersion: "2025-10-29.clover",
            isLiveMode: false));

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async Task<WebhookEvent> GetEventAsync(string stripeEventId)
    {
        await using var db = _database.CreateContext();

        return await db.WebhookEvents
            .AsNoTracking()
            .SingleAsync(e => e.StripeEventId == stripeEventId, TestContext.Current.CancellationToken);
    }

    public async Task<Subscription?> GetSubscriptionAsync(string stripeSubscriptionId)
    {
        await using var db = _database.CreateContext();

        return await db.Subscriptions
            .AsNoTracking()
            .Include(s => s.Plan)
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(
                s => s.StripeSubscriptionId == stripeSubscriptionId,
                TestContext.Current.CancellationToken);
    }

    public async Task<CheckoutAttempt> GetAttemptAsync(Guid id)
    {
        await using var db = _database.CreateContext();

        return await db.CheckoutAttempts
            .AsNoTracking()
            .SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
    }

    public async Task<Customer> GetCustomerAsync(Guid id)
    {
        await using var db = _database.CreateContext();

        return await db.Customers
            .AsNoTracking()
            .SingleAsync(c => c.Id == id, TestContext.Current.CancellationToken);
    }

    public async Task<int> CountSubscriptionsAsync()
    {
        await using var db = _database.CreateContext();

        return await db.Subscriptions.CountAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Returns a processed row to Pending, as the admin requeue button will.
    /// </summary>
    /// <remarks>
    /// This models the one case the inbox cannot prevent: a worker that died between the
    /// handler committing and the row being marked Processed. The event really does run twice.
    /// </remarks>
    public async Task RequeueAsync(string stripeEventId)
    {
        await using var db = _database.CreateContext();

        var stored = await db.WebhookEvents
            .SingleAsync(e => e.StripeEventId == stripeEventId, TestContext.Current.CancellationToken);

        stored.Requeue();

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public Task<WebhookDrainSummary> DrainAsync() =>
        Processor.DrainAsync(cancellationToken: TestContext.Current.CancellationToken);

    public void Dispose()
    {
        _provider.Dispose();
        _database.Dispose();
    }
}
