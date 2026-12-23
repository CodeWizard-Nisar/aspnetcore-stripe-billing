using System.Text.Json;
using System.Xml.Linq;

namespace Meterly.Tests.Configuration;

/// <summary>
/// Pins the configuration the web app and the worker must agree on.
/// </summary>
/// <remarks>
/// WHY A TEST THAT READS FILES OFF DISK, which is unusual enough to justify: Meterly runs as
/// two processes over one database. Meterly.Web receives webhooks and stores them;
/// Meterly.Jobs applies them. They read the same price mapping and the same keys — and
/// nothing in the compiler, the DI container or any other test notices when they stop
/// agreeing, because neither process is wrong on its own.
///
/// This is not hypothetical. Before Phase 3 step 5, Meterly.Jobs had no Plans section at all
/// and its own separate user-secrets store. Everything built, every test passed, checkout
/// worked, payments succeeded — and every subscription event dead-lettered eight attempts
/// later in a process nobody was tailing, because the handler could not map a price id to a
/// plan. The failure had no symptom anywhere a developer was looking.
///
/// The general shape of the bug is worth more than the specific instance: a configuration
/// value that two processes must share, where disagreement degrades silently rather than
/// crashing, needs something that fails when they diverge.
/// </remarks>
public class ProcessConfigurationParityTests
{
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        // appsettings.json in this repository carries // comments explaining each setting.
        // ASP.NET Core's own JSON configuration provider accepts them; the default
        // JsonDocument parser does not.
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [Fact]
    public void Both_processes_declare_the_same_plan_price_keys()
    {
        var web = ReadPriceKeys("src/Meterly.Web/appsettings.json");
        var jobs = ReadPriceKeys("src/Meterly.Jobs/appsettings.json");

        Assert.NotEmpty(web);

        // Set equality, not just a count: a key present in one and misspelled in the other is
        // exactly the failure this exists to catch.
        Assert.Equal(web, jobs);
    }

    [Fact]
    public void Both_processes_share_one_user_secrets_store()
    {
        // One store means one `dotnet user-secrets set` configures the whole application. Two
        // means the README's instructions silently configure half of it.
        var web = ReadUserSecretsId("src/Meterly.Web/Meterly.Web.csproj");
        var jobs = ReadUserSecretsId("src/Meterly.Jobs/Meterly.Jobs.csproj");

        Assert.False(string.IsNullOrWhiteSpace(web));
        Assert.Equal(web, jobs);
    }

    [Fact]
    public void Neither_process_ships_a_populated_stripe_key()
    {
        // The repository-wide scanner covers sk_live specifically. This covers the weaker
        // mistake of committing a working TEST key, which leaks nothing dangerous but does
        // hand every reader of a public repository the ability to write to a real Stripe
        // account's test data.
        foreach (var path in (string[])["src/Meterly.Web/appsettings.json", "src/Meterly.Jobs/appsettings.json"])
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot, path)), JsonOptions);

            var stripe = document.RootElement.GetProperty("Stripe");

            foreach (var property in stripe.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                Assert.True(
                    string.IsNullOrEmpty(property.Value.GetString()),
                    $"{path} ships a value for Stripe:{property.Name}. Keys belong in user-secrets.");
            }
        }
    }

    private static SortedSet<string> ReadPriceKeys(string relativePath)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepositoryRoot, relativePath)),
            JsonOptions);

        Assert.True(
            document.RootElement.TryGetProperty("Plans", out var plans),
            $"{relativePath} has no Plans section. Both processes read the price mapping: the " +
            "web app to create a checkout session, the worker to map a webhook's price id back " +
            "to a plan.");

        return [.. plans.GetProperty("Prices").EnumerateObject().Select(p => p.Name)];
    }

    private static string? ReadUserSecretsId(string relativePath) =>
        XDocument
            .Load(Path.Combine(RepositoryRoot, relativePath))
            .Descendants("UserSecretsId")
            .FirstOrDefault()
            ?.Value;

    /// <summary>
    /// Walks up from the test binary until it finds the solution file.
    /// </summary>
    /// <remarks>
    /// Rather than a relative path from the working directory, which differs between `dotnet
    /// test`, an IDE's test runner and CI — and fails as "file not found" in a way that looks
    /// like the configuration is missing rather than the test being lost.
    /// </remarks>
    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (directory.GetFiles("Meterly.slnx").Length > 0)
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"Could not find Meterly.slnx above {AppContext.BaseDirectory}.");
    }
}
