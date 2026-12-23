using System.Security.Claims;
using System.Text.Encodings.Web;
using Meterly.Core.Customers;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Meterly.Billing.Checkout;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meterly.Tests.Web;

/// <summary>
/// Boots the real Meterly.Web application in memory, with SQL Server swapped for the EF
/// in-memory provider and a test authentication handler in place of the cookie.
/// </summary>
/// <remarks>
/// WHY drive the real application rather than call the handler method directly: the
/// properties worth testing here are not in the handler body. "An unauthenticated caller
/// gets 401" depends on RequireAuthorization being on the group, on UseAuthentication
/// running before UseAuthorization, and on the cookie events returning 401 instead of a
/// 302. All three are wiring, and a unit test of the handler passes happily while every
/// one of them is broken.
///
/// WHY the in-memory EF provider is acceptable HERE and would not be for Phase 3: these
/// tests assert HTTP behaviour, not SQL behaviour. Nothing here depends on a unique index
/// firing, which is exactly what the in-memory provider cannot do — and is precisely why
/// the webhook inbox tests in Phase 3 will need a real database.
/// </remarks>
/// <param name="useRelationalDatabase">
/// True to back the application with in-process SQLite instead of the EF in-memory provider.
/// Needed by any test whose claim is about the DATABASE rather than about HTTP — the inbox's
/// unique index above all, which the in-memory provider does not enforce and never will. See
/// <see cref="SqliteDatabase"/> for what that does and does not prove.
/// </param>
public sealed class MeterlyWebFactory(
    Dictionary<string, string?>? configuration = null,
    bool useRelationalDatabase = false)
    : WebApplicationFactory<Program>
{
    private SqliteDatabase? _sqlite;

    public Guid SeededCustomerId { get; } = Guid.CreateVersion7();

    /// <summary>Set to null to simulate a signed cookie whose customer row has gone.</summary>
    public Guid? AuthenticatedCustomerId { get; set; }

    /// <summary>False to exercise the unauthenticated path.</summary>
    public bool IsAuthenticated { get; set; } = true;

    /// <summary>The stand-in for Stripe. Inspect it to see what the endpoint sent.</summary>
    public FakeCheckoutSessionGateway Gateway { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // A value must be present or AddMeterlyInfrastructure throws; the
                // registration is replaced below, so it is never connected to.
                ["ConnectionStrings:Meterly"] = "Server=unused;Database=unused;",
                ["Plans:Prices:pro-monthly"] = "price_pro_monthly_test",
                ["Plans:Prices:scale-monthly"] = "price_scale_monthly_test",
                // A syntactically valid TEST key, so the endpoint's IsConfigured guard
                // passes and StripeOptions.Validate() is satisfied. Nothing ever reaches
                // Stripe: ICheckoutSessionGateway is replaced below.
                ["Stripe:SecretKey"] = "sk_test_meterly_tests_only",
                ["Stripe:PublishableKey"] = "pk_test_meterly_tests_only",
                ["Stripe:WebhookSigningSecret"] = "whsec_meterly_tests_only",
                // pro-yearly and scale-yearly are deliberately left unconfigured so a test
                // can assert the 503 path.
            });

            if (configuration is not null)
            {
                config.AddInMemoryCollection(configuration);
            }
        });

        builder.ConfigureServices(services =>
        {
            // Swapping the database provider needs more than removing
            // DbContextOptions<T>, which is the advice you find everywhere and which
            // stopped being sufficient in EF Core 9. AddDbContext also registers an
            // IDbContextOptionsConfiguration<T>, and THAT is what carries UseSqlServer.
            // Leave it behind and EF sees two providers registered and throws:
            //
            //   "Services for database providers 'SqlServer', 'InMemory' have been
            //    registered in the service provider. Only a single database provider can
            //    be registered."
            //
            // Matched by name rather than by the closed generic type so this keeps working
            // if the interface moves namespace in a future EF release.
            var databaseRegistrations = services
                .Where(d =>
                    d.ServiceType == typeof(DbContextOptions<MeterlyDbContext>)
                    || d.ServiceType == typeof(DbContextOptions)
                    || d.ServiceType == typeof(MeterlyDbContext)
                    || (d.ServiceType.IsGenericType
                        && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal)))
                .ToList();

            foreach (var registration in databaseRegistrations)
            {
                services.Remove(registration);
            }

            if (useRelationalDatabase)
            {
                // Created here, once, and held for the factory's lifetime: a SQLite in-memory
                // database lives exactly as long as a connection to it. Every request shares
                // the one connection, which is fine because these tests issue requests in
                // sequence and would not be fine under real concurrency.
                _sqlite = new SqliteDatabase();

                services.AddDbContext<MeterlyDbContext>(options => options
                    .UseSqlite(_sqlite.Connection)
                    .ReplaceService<IModelCustomizer, SqliteModelCustomizer>());
            }
            else
            {
                // WHY a field and not an expression inline: AddDbContext registers
                // DbContextOptions<T> as SCOPED, so the options lambda runs once per scope —
                // which is once per request. A name generated inside it gives every request
                // its own empty database. (Computed here rather than in a field because
                // ConfigureServices itself runs only once.)
                var databaseName = $"meterly-tests-{Guid.CreateVersion7()}";

                services.AddDbContext<MeterlyDbContext>(options =>
                    options.UseInMemoryDatabase(databaseName)
                        // The in-memory provider warns that it cannot honour transactions.
                        // Suppressed because these tests do not assert transactional
                        // behaviour; the ones that do pass useRelationalDatabase: true.
                        .ConfigureWarnings(w =>
                            w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
            }

            // Replace cookie authentication with a handler we can steer per test.
            services.AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                    TestAuthHandler.SchemeName, _ => { });

            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            });

            // Replace the Stripe gateway with the fake. Registered as both the
            // interface and the concrete type so a test can read what it was asked for.
            services.RemoveAll<ICheckoutSessionGateway>();
            services.AddSingleton(Gateway);
            services.AddSingleton<ICheckoutSessionGateway>(Gateway);

            services.AddSingleton(this);
        });
    }

    /// <summary>Seeds the customer the tests sign in as, and returns a client.</summary>
    public async Task<HttpClient> CreateSignedInClientAsync()
    {
        await SeedAsync();
        AuthenticatedCustomerId = SeededCustomerId;
        IsAuthenticated = true;

        return CreateClient();
    }

    public async Task SeedAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        await db.Database.EnsureCreatedAsync();

        if (!await db.Customers.AnyAsync(c => c.Id == SeededCustomerId))
        {
            var customer = new Customer("tester@example.com", "Tester");

            // The entity generates its own id, so reflect the generated value back rather
            // than fighting the encapsulation that keeps Id private elsewhere.
            typeof(Meterly.Core.Common.Entity)
                .GetProperty(nameof(Meterly.Core.Common.Entity.Id))!
                .SetValue(customer, SeededCustomerId);

            db.Customers.Add(customer);
            await db.SaveChangesAsync();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing)
        {
            // Closes the connection, which is what actually deletes a SQLite in-memory
            // database. Ordered after the base call so the host has finished with it first.
            _sqlite?.Dispose();
            _sqlite = null;
        }
    }
}

/// <summary>Issues whatever principal the factory is currently configured to issue.</summary>
public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    MeterlyWebFactory factory)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!factory.IsAuthenticated)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new(ClaimTypes.Name, "Tester") };

        // Null models the awkward real case: a validly signed cookie that carries no
        // usable customer id, because it was issued by an older build or survived a key
        // rotation.
        if (factory.AuthenticatedCustomerId is { } id)
        {
            claims.Add(new Claim(MeterlyClaims.CustomerId, id.ToString()));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(principal, SchemeName)));
    }
}
