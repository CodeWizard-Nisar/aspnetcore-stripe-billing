using Meterly.Infrastructure;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddMeterlyInfrastructure(builder.Configuration);

// WHY a health check this early: docker-compose needs something to wait on, and the
// Jobs worker needs to know the schema is up before it starts sweeping. "The process
// started" is not the same as "the database is reachable".
builder.Services.AddHealthChecks()
    .AddDbContextCheck<MeterlyDbContext>("database");

var app = builder.Build();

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
    await db.Database.MigrateAsync();
    await PlanSeeder.SeedAsync(db);
}
else
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();

app.MapRazorPages();
app.MapHealthChecks("/health");

app.Run();

/// <summary>
/// Exposed so Phase 6's integration tests can drive the real application through
/// WebApplicationFactory&lt;Program&gt;. A top-level-statements Program is internal by
/// default, and the test project would otherwise need InternalsVisibleTo.
/// </summary>
public partial class Program;
