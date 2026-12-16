using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Meterly database and its interceptors.
    /// </summary>
    public static IServiceCollection AddMeterlyInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Meterly")
            ?? throw new InvalidOperationException(
                "Connection string 'Meterly' is not configured. See .env.example and " +
                "docs/getting-started.md.");

        // TimeProvider.System unless a test has already registered a fake. Phase 4
        // replaces this with a clock driven by a Stripe Test Clock.
        services.TryAddSingletonTimeProvider();

        services.AddSingleton<TimestampInterceptor>();

        services.AddDbContext<MeterlyDbContext>((sp, options) =>
        {
            options.UseSqlServer(connectionString, sql =>
            {
                // WHY retry-on-failure is not optional for a billing app: SQL Server (and
                // Azure SQL especially) drops connections during failover and throttling.
                // A transient drop inside a webhook handler would otherwise dead-letter a
                // perfectly good event, and a drop inside the reconciliation job would
                // raise a pile of false mismatches.
                sql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null);

                sql.MigrationsHistoryTable("__MeterlyMigrations");

                sql.CommandTimeout(30);
            });

            options.AddInterceptors(sp.GetRequiredService<TimestampInterceptor>());

            // WHY thread-safe lazy loading is left off entirely: a lazily-loaded
            // navigation inside a webhook handler turns one event into N queries, and
            // inside a reconciliation sweep over 10,000 customers it turns one job into
            // an outage. Every load in this codebase is explicit.
        });

        return services;
    }

    private static void TryAddSingletonTimeProvider(this IServiceCollection services)
    {
        if (services.All(d => d.ServiceType != typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }
}
