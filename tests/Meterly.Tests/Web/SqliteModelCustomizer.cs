using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Meterly.Tests.Web;

/// <summary>
/// Makes <see cref="DateTimeOffset"/> comparable and sortable on SQLite.
/// </summary>
/// <remarks>
/// THE LIMITATION THIS WORKS AROUND, which is worth knowing before anyone reaches for SQLite
/// as a stand-in for SQL Server: SQLite has no date or time type at all. EF Core's provider
/// can read and write a DateTimeOffset, but it cannot translate a COMPARISON or an ORDER BY on
/// one — the query simply fails to translate, at runtime, with "could not be translated".
///
/// That is not a corner case for this phase. Every query the processor runs compares dates:
/// "is this row due yet" is NextAttemptAt &lt;= now, "which stalled" is LastAttemptAt &lt;
/// cutoff, and the drain order is ORDER BY EventCreatedAt. Without this, none of them run.
///
/// The fix EF Core's own documentation recommends is a value converter into something the
/// engine can order. This one converts to a round-trip UTC string, chosen over EF's built-in
/// DateTimeOffsetToBinaryConverter for two reasons: it is lossless to the tick, and its
/// ordering is obvious by inspection rather than resting on how a packed integer lays out its
/// bits. Everything Meterly stores is UTC, so a fixed-width ISO-8601 string sorts
/// lexicographically in exactly the order the instants occur.
///
/// WHY AN IModelCustomizer rather than editing the entity configurations: this must not touch
/// the production model. SQL Server's datetimeoffset is the right column type and the
/// migrations are written for it. Replacing the model customizer lets the test post-process
/// the model AFTER OnModelCreating has run, so the shared configuration stays untouched and
/// this applies only to contexts built with UseSqlite.
///
/// And the honest consequence, which is the same one the fixture itself carries: the test
/// database now differs from production in one more way. SchemaTests is what covers the shape
/// of the real schema; this covers behaviour.
/// </remarks>
public sealed class SqliteModelCustomizer(ModelCustomizerDependencies dependencies)
    : ModelCustomizer(dependencies)
{
    private static readonly ValueConverter<DateTimeOffset, string> Converter = new(
        value => value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture),
        text => DateTimeOffset.ParseExact(
            text,
            "yyyy-MM-ddTHH:mm:ss.fffffffZ",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        // Runs OnModelCreating and every IEntityTypeConfiguration first. This only adjusts
        // what they produced.
        base.Customize(modelBuilder, context);

        var dateProperties = modelBuilder.Model
            .GetEntityTypes()
            .SelectMany(entity => entity.GetProperties())
            .Where(property =>
                property.ClrType == typeof(DateTimeOffset)
                || property.ClrType == typeof(DateTimeOffset?));

        foreach (var property in dateProperties)
        {
            property.SetValueConverter(Converter);

            // Cleared so the provider picks TEXT rather than inheriting a type name resolved
            // for SQL Server. Harmless where nothing set one; necessary if anybody ever does.
            property.SetColumnType(null);
        }
    }
}
