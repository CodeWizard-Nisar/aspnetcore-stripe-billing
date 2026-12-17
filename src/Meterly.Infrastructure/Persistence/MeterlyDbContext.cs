using Meterly.Core.Billing;
using Meterly.Core.Catalog;
using Meterly.Core.Checkout;
using Meterly.Core.Customers;
using Meterly.Core.Integration;
using Meterly.Core.Subscriptions;
using Meterly.Core.Usage;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Infrastructure.Persistence;

/// <summary>
/// The Meterly database. One context for the whole application.
/// </summary>
/// <remarks>
/// WHY one context rather than a per-module context: the reconciliation job joins
/// subscriptions to invoices to payments to usage in a single query. Splitting those
/// across contexts means either distributed transactions or in-memory joins, both of
/// which are worse than the coupling they avoid at this size.
/// </remarks>
public class MeterlyDbContext(DbContextOptions<MeterlyDbContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Plan> Plans => Set<Plan>();

    /// <summary>
    /// Intent log for checkout. Written before Stripe is called; see
    /// <see cref="CheckoutAttempt"/> for why that ordering is the whole point.
    /// </summary>
    public DbSet<CheckoutAttempt> CheckoutAttempts => Set<CheckoutAttempt>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<Invoice> Invoices => Set<Invoice>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<CreditPack> CreditPacks => Set<CreditPack>();

    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();

    /// <summary>The webhook inbox. See <see cref="WebhookEvent"/> for why it exists.</summary>
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();

    public DbSet<ReconciliationIssue> ReconciliationIssues => Set<ReconciliationIssue>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Configurations are one class per entity in Persistence/Configurations.
        // WHY not attributes on the entities: data annotations would put EF Core types
        // into Meterly.Core, which is the one thing this architecture forbids. Fluent
        // configuration keeps persistence concerns on the persistence side of the line —
        // the entity does not know it is ever stored.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(MeterlyDbContext).Assembly);

        base.OnModelCreating(modelBuilder);
    }
}
