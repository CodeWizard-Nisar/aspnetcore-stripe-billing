using Meterly.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Meterly.Tests.Web;

/// <summary>
/// An in-process SQLite database that really enforces unique indexes.
/// </summary>
/// <remarks>
/// WHY THIS EXISTS, AND WHY IT IS NOT THE EF IN-MEMORY PROVIDER: the in-memory provider does
/// not enforce unique indexes. It does not enforce any constraint — it is a dictionary with a
/// LINQ provider bolted on. For every test written so far that has been fine, because they
/// assert HTTP behaviour. It is useless for step 2, where the entire claim being made is that
/// the DATABASE rejects the second insert. A test of exactly-once delivery against a provider
/// with no uniqueness would pass while the mechanism did not exist.
///
/// WHY SQLITE AND NOT SQL SERVER, honestly: SQL Server is what this project runs on and is
/// what the migrations are written for, and a test against it would be strictly better. It
/// needs a server, which a test suite that must run on a fresh clone cannot assume. SQLite is
/// the closest thing that is a real relational engine — real transactions, real unique
/// indexes, real constraint violations — while living entirely inside the test process.
///
/// WHAT THIS DOES NOT PROVE, stated plainly so nobody mistakes a green run for a guarantee:
/// SQLite is not SQL Server. It raises a different error for a unique violation, it has no
/// rowversion type, and it does not have SQL Server's locking behaviour. So this fixture
/// proves that the second insert of a duplicate event id FAILS and that the endpoint handles
/// that failure correctly. It does not prove that the production migration creates the index,
/// which is what SchemaTests asserts against the model and the generated SQL, and it does not
/// prove SQL Server's concurrency behaviour under real contention, which only a real server
/// can. That combination is deliberate, and it is also exactly why the duplicate-detection
/// code in the endpoint does not match on a provider-specific error number.
///
/// The connection is held open for the lifetime of the fixture because a SQLite in-memory
/// database exists only as long as a connection to it does. Close the last one and the schema
/// and every row vanish — which, if you dispose it between arrange and act, presents as a
/// baffling "no such table".
/// </remarks>
public sealed class SqliteDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MeterlyDbContext> _options;

    public SqliteDatabase()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<MeterlyDbContext>()
            .UseSqlite(_connection)
            // SQLite cannot compare or order a DateTimeOffset. Every query the inbox processor
            // runs does one. See SqliteModelCustomizer.
            .ReplaceService<IModelCustomizer, SqliteModelCustomizer>()
            .Options;

        using var context = new MeterlyDbContext(_options);

        // EnsureCreated rather than Migrate: the migrations contain SQL Server syntax, and
        // the point here is the model's constraints, not the migration's text.
        context.Database.EnsureCreated();
    }

    public SqliteConnection Connection => _connection;

    /// <summary>A fresh context over the same database. One per logical unit of work.</summary>
    public MeterlyDbContext CreateContext() => new(_options);

    public void Dispose() => _connection.Dispose();
}
