namespace Meterly.Web.Authentication;

/// <summary>
/// Who may see the admin area.
/// </summary>
/// <remarks>
/// WHY A CONFIGURATION LIST RATHER THAN AN IsAdmin COLUMN, which is the obvious design: a
/// column needs a way to set it, and a way to set it needs an answer to "who may grant
/// admin" — which is a whole permissions model, a migration, and an audit trail, none of
/// which teaches anything about Stripe. A configuration list has none of that and one real
/// property: it cannot be changed by anything the application itself does. No SQL injection,
/// no mass-assignment bug and no compromised account can add an admin, because the list is
/// not in the database.
///
/// Its limitation is equally plain and belongs in the open: changing it is a deployment.
/// That is the correct trade for a reference project and the wrong one for a product with
/// an operations team, which wants roles, groups and an audit log — supplied by an IdP, not
/// hand-rolled.
///
/// WHY EMAIL AND NOT CUSTOMER ID: the id of a seeded demo customer differs per machine, so a
/// committed appsettings could not name one. Email is what the person actually types to sign
/// in. The comparison is case-insensitive, because email addresses are not case-sensitive in
/// the part that matters and nobody types their own address consistently.
/// </remarks>
public sealed class AdminOptions
{
    public const string SectionName = "Admin";

    /// <summary>Email addresses that get the admin claim at sign-in.</summary>
    public IList<string> Emails { get; init; } = [];

    /// <summary>Whether this email is configured as an administrator.</summary>
    /// <remarks>
    /// Returns false for a blank email rather than treating it as a match against a blank
    /// entry in configuration. An empty string in an appsettings array is easy to leave
    /// behind while editing, and "everyone with no email is an admin" is not a failure mode
    /// worth leaving available.
    /// </remarks>
    public bool IsAdmin(string? email) =>
        !string.IsNullOrWhiteSpace(email)
        && Emails.Any(configured =>
            !string.IsNullOrWhiteSpace(configured)
            && string.Equals(configured.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase));
}
