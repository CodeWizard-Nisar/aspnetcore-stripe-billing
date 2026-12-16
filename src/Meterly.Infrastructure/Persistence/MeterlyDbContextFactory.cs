using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Meterly.Infrastructure.Persistence;

/// <summary>
/// Used only by <c>dotnet ef</c> at design time.
/// </summary>
/// <remarks>
/// WHY this exists: `dotnet ef migrations add` needs to construct a DbContext without
/// running the web application's startup, and without a real database. Without a factory
/// it tries to boot Meterly.Web's host, which needs configuration, user-secrets and a
/// Stripe key — so generating a migration would require a fully configured machine.
///
/// The connection string here is deliberately a placeholder: migrations are GENERATED
/// from the model, not from a live database, so nothing ever connects. Note that it
/// contains no credentials, which is the point — this file is committed.
/// </remarks>
public class MeterlyDbContextFactory : IDesignTimeDbContextFactory<MeterlyDbContext>
{
    public MeterlyDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MeterlyDbContext>()
            .UseSqlServer(
                "Server=(localdb)\\mssqllocaldb;Database=Meterly.DesignTime;Trusted_Connection=True;",
                sql => sql.MigrationsHistoryTable("__MeterlyMigrations"))
            .Options;

        return new MeterlyDbContext(options);
    }
}
