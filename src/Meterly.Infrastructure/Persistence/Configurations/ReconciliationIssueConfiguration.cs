using Meterly.Core.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Meterly.Infrastructure.Persistence.Configurations;

public class ReconciliationIssueConfiguration : IEntityTypeConfiguration<ReconciliationIssue>
{
    public void Configure(EntityTypeBuilder<ReconciliationIssue> builder)
    {
        builder.ToTable("ReconciliationIssues");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.RowVersion).IsRowVersion();

        builder.Property(r => r.IssueType).HasConversion<string>().HasMaxLength(48).IsRequired();
        builder.Property(r => r.Severity).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(r => r.EntityType).HasMaxLength(100).IsRequired();
        builder.Property(r => r.ProviderObjectId).HasMaxLength(255);
        builder.Property(r => r.Description).HasMaxLength(1000).IsRequired();
        builder.Property(r => r.LocalValue).HasMaxLength(1000);
        builder.Property(r => r.ProviderValue).HasMaxLength(1000);
        builder.Property(r => r.ResolutionNote).HasMaxLength(2000);

        // Lets the nightly job find an existing OPEN issue for the same problem and
        // re-stamp it, instead of inserting a 30th copy. Not unique: the same entity can
        // legitimately have two different kinds of issue at once (a status mismatch AND
        // an amount mismatch), and once resolved, a recurrence should open a fresh row
        // rather than reanimate a closed one.
        builder
            .HasIndex(r => new { r.IssueType, r.EntityType, r.LocalEntityId, r.ProviderObjectId })
            .HasFilter("[ResolvedAt] IS NULL");

        // Serves the admin reconciliation view: open issues, worst first.
        builder
            .HasIndex(r => new { r.Severity, r.DetectedAt })
            .HasFilter("[ResolvedAt] IS NULL");

        builder.Ignore(r => r.Fingerprint);
        builder.Ignore(r => r.IsResolved);
    }
}
