using Meterly.Billing;
using Meterly.Billing.Catalog;
using Meterly.Billing.Configuration;
using Meterly.Infrastructure;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Meterly.Web.Endpoints;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddMeterlyInfrastructure(builder.Configuration);
builder.Services.AddMeterlyBilling(builder.Configuration);
builder.Services.AddMeterlyAuthentication(builder.Configuration);

// WHY a health check this early: docker-compose needs something to wait on, and the
// Jobs worker needs to know the schema is up before it starts sweeping. "The process
// started" is not the same as "the database is reachable".
builder.Services.AddHealthChecks()
    .AddDbContextCheck<MeterlyDbContext>("database");

var app = builder.Build();

// Report catalogue problems once, at startup, rather than at a customer's checkout.
BillingServiceCollectionExtensions.LogCatalogueConfiguration(
    app.Services.GetRequiredService<PlanCatalogue>(),
    app.Logger);

BillingServiceCollectionExtensions.LogStripeConfiguration(
    app.Services.GetRequiredService<StripeOptions>(),
    app.Logger);

// Phase 1 applies migrations at startup for developer convenience.
//
// WHY THIS IS NOT WHAT YOU DO IN PRODUCTION, stated here so the shortcut is honest:
// Migrate() takes a schema lock, so N instances starting at once contend on it, and a
// rolling deploy runs it from a pod that may be rolled back a minute later. Worse, the
// app needs DDL rights on its own database for this to work, which it otherwise should
// not have. In production migrations are a separate, ordered deployment step (`dotnet ef
// database update` or a generated idempotent script) that runs once, before the new code
// is live. Phase 6's docs cover this properly.
if (app.Environment.IsDevelopment())
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

    try
    {
        await db.Database.MigrateAsync();
        await PlanSeeder.SeedAsync(db);
    }
    catch (SqlException ex)
    {
        // WHY catch and re-explain rather than letting it bubble: the raw SqlException for
        // an unreachable server is "A network-related or instance-specific error occurred
        // while establishing a connection to SQL Server", which is true, unhelpful, and
        // sends people hunting for a bug in the application. On a fresh clone the cause is
        // almost always that the database container is not running yet. An error message
        // that names the fix is worth the six lines.
        app.Logger.LogCritical(
            ex,
            "Could not reach SQL Server. Is the database container running? Start it with:\n" +
            "    docker compose up -d sqlserver\n" +
            "then wait ~30s for it to accept logins and try again. Check it with:\n" +
            "    docker compose ps\n" +
            "    docker compose logs sqlserver\n" +
            "If port 1433 is already in use on this machine, set MSSQL_PORT in .env and " +
            "update the port in appsettings.Development.json to match.\n" +
            "No Docker? On Windows, SQL Server LocalDB works instead and needs no admin " +
            "rights. See docs/getting-started.md.");

        throw;
    }
}
else
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

// Order matters and is not arbitrary: routing decides WHICH endpoint, authentication
// decides WHO the caller is, authorization decides whether that who may reach that
// endpoint. UseAuthentication before UseAuthorization, both after UseRouting.
// Get this wrong and [Authorize] silently sees an anonymous principal on every request.
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapCheckoutEndpoints();
app.MapWebhookEndpoints();
app.MapHealthChecks("/health");

app.Run();

/// <summary>
/// Exposed so Phase 6's integration tests can drive the real application through
/// WebApplicationFactory&lt;Program&gt;. A top-level-statements Program is internal by
/// default, and the test project would otherwise need InternalsVisibleTo.
/// </summary>
public partial class Program;
