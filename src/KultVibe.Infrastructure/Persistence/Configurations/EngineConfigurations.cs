using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Domain.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KultVibe.Infrastructure.Persistence.Configurations;

// Tournament engine tables (Prompt 6). Additive only; enums as strings, UTC times.

public class OrganisationConfiguration : IEntityTypeConfiguration<Organisation>
{
    public static readonly DateTime SeededAt = new(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

    public void Configure(EntityTypeBuilder<Organisation> builder)
    {
        builder.ToTable("Organisations");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Name).HasMaxLength(60).IsRequired();
        builder.Property(o => o.NameNormalized).HasMaxLength(60).IsRequired();
        builder.HasIndex(o => o.NameNormalized).IsUnique();
        builder.Property(o => o.Slug).HasMaxLength(30).IsRequired();
        builder.HasIndex(o => o.Slug).IsUnique();
        builder.Property(o => o.Bio).HasMaxLength(500);
        builder.Property(o => o.ContactEmail).HasMaxLength(254);
        builder.Property(o => o.City).HasMaxLength(40);
        builder.Property(o => o.Website).HasMaxLength(200);
        builder.Property(o => o.XHandle).HasMaxLength(40);
        builder.Property(o => o.Instagram).HasMaxLength(40);
        builder.Property(o => o.Discord).HasMaxLength(200);
        builder.Property(o => o.LogoUrl).HasMaxLength(500);
        builder.Property(o => o.LogoPublicId).HasMaxLength(200);
        builder.Property(o => o.ReviewNote).HasMaxLength(300);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(o => o.Status);
        builder.HasIndex(o => o.OwnerUserId);
        builder.HasOne<User>().WithMany().HasForeignKey(o => o.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        // KultVibe's own organisation: runs the Founders Cup and owns tournaments created before Prompt 6.
        builder.HasData(new Organisation
        {
            Id = Organisation.PlatformId, Name = "KultVibe", NameNormalized = "kultvibe", Slug = Organisation.PlatformSlug,
            Status = OrganisationStatus.Approved, IsPlatform = true, City = "Lagos", Website = "https://www.kultvibe.com",
            Bio = "Official KultVibe tournaments.", CreatedAt = SeededAt, UpdatedAt = SeededAt, ReviewedAt = SeededAt,
        });
    }
}

public class OrganisationMemberConfiguration : IEntityTypeConfiguration<OrganisationMember>
{
    public void Configure(EntityTypeBuilder<OrganisationMember> builder)
    {
        builder.ToTable("OrganisationMembers");
        builder.HasKey(m => new { m.OrganisationId, m.UserId });
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(m => m.UserId);
        builder.Ignore(m => m.CanManageTournaments);
        builder.HasOne<Organisation>().WithMany().HasForeignKey(m => m.OrganisationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class RefereeScopeConfiguration : IEntityTypeConfiguration<RefereeScope>
{
    public void Configure(EntityTypeBuilder<RefereeScope> builder)
    {
        builder.ToTable("RefereeScopes");
        builder.HasKey(s => s.Id);
        builder.HasIndex(s => new { s.UserId, s.OrganisationId }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Organisation>().WithMany().HasForeignKey(s => s.OrganisationId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class TournamentEntryConfiguration : IEntityTypeConfiguration<TournamentEntry>
{
    public void Configure(EntityTypeBuilder<TournamentEntry> builder)
    {
        builder.ToTable("TournamentEntries");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.DisplayName).HasMaxLength(40).IsRequired();
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(e => e.IsCheckedIn);
        builder.HasIndex(e => new { e.TournamentId, e.Status });
        builder.HasIndex(e => new { e.TournamentId, e.UserId }).IsUnique().HasFilter("[UserId] IS NOT NULL");
        builder.HasIndex(e => new { e.TournamentId, e.TeamId }).IsUnique().HasFilter("[TeamId] IS NOT NULL");
        builder.HasIndex(e => e.CaptainUserId);
        builder.HasOne<Tournament>().WithMany().HasForeignKey(e => e.TournamentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.CaptainUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Team>().WithMany().HasForeignKey(e => e.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TournamentEntryMemberConfiguration : IEntityTypeConfiguration<TournamentEntryMember>
{
    public void Configure(EntityTypeBuilder<TournamentEntryMember> builder)
    {
        builder.ToTable("TournamentEntryMembers");
        builder.HasKey(m => new { m.EntryId, m.UserId });
        builder.HasIndex(m => m.UserId);
        builder.HasOne<TournamentEntry>().WithMany().HasForeignKey(m => m.EntryId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TournamentMatchConfiguration : IEntityTypeConfiguration<TournamentMatch>
{
    public void Configure(EntityTypeBuilder<TournamentMatch> builder)
    {
        builder.ToTable("TournamentMatches");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Section).HasConversion<string>().HasMaxLength(20);
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(m => m.SlotA).HasConversion<string>().HasMaxLength(10);
        builder.Property(m => m.SlotB).HasConversion<string>().HasMaxLength(10);
        builder.Property(m => m.RowVersion).IsRowVersion();
        builder.Ignore(m => m.IsFinished);
        builder.Ignore(m => m.IsPlayable);
        // TDD 4: matches by tournament and round.
        builder.HasIndex(m => new { m.TournamentId, m.Section, m.Round, m.Position });
        builder.HasIndex(m => new { m.Status, m.ResponseDeadline });
        builder.HasIndex(m => m.EntryAId);
        builder.HasIndex(m => m.EntryBId);
        builder.HasOne<Tournament>().WithMany().HasForeignKey(m => m.TournamentId).OnDelete(DeleteBehavior.Cascade);
        builder.ToTable(t => t.HasCheckConstraint("CK_TournamentMatches_TwoSides", "[EntryAId] IS NULL OR [EntryBId] IS NULL OR [EntryAId] <> [EntryBId]"));
    }
}

public class MatchSubmissionConfiguration : IEntityTypeConfiguration<MatchSubmission>
{
    public void Configure(EntityTypeBuilder<MatchSubmission> builder)
    {
        builder.ToTable("MatchSubmissions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.ClipUrl).HasMaxLength(500);
        builder.Property(s => s.Ip).HasMaxLength(64);
        builder.Property(s => s.DeviceFingerprint).HasMaxLength(128);
        builder.HasIndex(s => new { s.MatchId, s.CreatedAt });
        builder.HasIndex(s => s.Ip);
        builder.HasOne<TournamentMatch>().WithMany().HasForeignKey(s => s.MatchId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(s => s.SubmittedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class MatchEvidenceConfiguration : IEntityTypeConfiguration<MatchEvidence>
{
    public void Configure(EntityTypeBuilder<MatchEvidence> builder)
    {
        builder.ToTable("MatchEvidence");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.PublicId).HasMaxLength(200).IsRequired();
        builder.HasIndex(e => e.PublicId).IsUnique();
        builder.Property(e => e.Format).HasMaxLength(10).IsRequired();
        builder.Property(e => e.PerceptualHash).HasMaxLength(32);
        builder.HasIndex(e => e.MatchId);
        builder.HasIndex(e => e.PerceptualHash);
        builder.HasOne<MatchSubmission>().WithMany().HasForeignKey(e => e.SubmissionId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class MatchFlagConfiguration : IEntityTypeConfiguration<MatchFlag>
{
    public void Configure(EntityTypeBuilder<MatchFlag> builder)
    {
        builder.ToTable("MatchFlags");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(f => f.Detail).HasMaxLength(300).IsRequired();
        builder.HasIndex(f => new { f.MatchId, f.Kind });
        builder.HasOne<TournamentMatch>().WithMany().HasForeignKey(f => f.MatchId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class DisputeConfiguration : IEntityTypeConfiguration<Dispute>
{
    public void Configure(EntityTypeBuilder<Dispute> builder)
    {
        builder.ToTable("Disputes");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Reason).HasMaxLength(500).IsRequired();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.Ruling).HasConversion<string>().HasMaxLength(20);
        builder.Property(d => d.RuleApplied).HasMaxLength(120);
        builder.Property(d => d.RulingReason).HasMaxLength(1000);
        builder.Property(d => d.RowVersion).IsRowVersion();
        builder.Ignore(d => d.IsOpen);
        // TDD 4: disputes by status and SLA deadline.
        builder.HasIndex(d => new { d.Status, d.SlaDeadline });
        builder.HasIndex(d => d.MatchId);
        builder.HasIndex(d => d.ClaimedByUserId);
        builder.HasIndex(d => d.OrganisationId);
        builder.HasIndex(d => d.TournamentId);
        builder.HasOne<TournamentMatch>().WithMany().HasForeignKey(d => d.MatchId).OnDelete(DeleteBehavior.Cascade);
    }
}
