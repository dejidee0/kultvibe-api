using KultVibe.Domain.Admin;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Domain.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KultVibe.Infrastructure.Persistence.Configurations;

// Profiles, Compete, Notifications, Admin and AI tables (Phase 2, Prompt 3). Enums as strings, UTC times.

public class RankThresholdConfiguration : IEntityTypeConfiguration<RankThreshold>
{
    public void Configure(EntityTypeBuilder<RankThreshold> builder)
    {
        builder.ToTable("RankThresholds");
        builder.HasKey(t => t.Tier);
        builder.Property(t => t.Tier).HasMaxLength(30);
        builder.Property(t => t.Label).HasMaxLength(40).IsRequired();
        builder.HasIndex(t => t.MinElo).IsUnique();
        builder.HasData(RankThreshold.Defaults.Select(t => new RankThreshold { Tier = t.Tier, Label = t.Label, MinElo = t.MinElo, SortOrder = t.SortOrder }));
    }
}

public class PlayerRatingConfiguration : IEntityTypeConfiguration<PlayerRating>
{
    public void Configure(EntityTypeBuilder<PlayerRating> builder)
    {
        builder.ToTable("PlayerRatings");
        builder.HasKey(r => new { r.UserId, r.Game });
        builder.Property(r => r.Game).HasMaxLength(40);
        builder.Property(r => r.RowVersion).IsRowVersion();
        builder.HasIndex(r => new { r.Game, r.Elo });
        builder.HasIndex(r => r.Elo);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class EloHistoryConfiguration : IEntityTypeConfiguration<EloHistory>
{
    public void Configure(EntityTypeBuilder<EloHistory> builder)
    {
        builder.ToTable("EloHistory");
        builder.HasKey(h => h.Id);
        builder.Property(h => h.Game).HasMaxLength(40).IsRequired();
        builder.Property(h => h.City).HasMaxLength(40);
        builder.Property(h => h.Region).HasMaxLength(40);
        builder.HasIndex(h => new { h.UserId, h.CreatedAt });
        builder.HasIndex(h => new { h.CreatedAt, h.City });
        builder.HasIndex(h => h.MatchId);
        builder.HasOne<User>().WithMany().HasForeignKey(h => h.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Match>().WithMany().HasForeignKey(h => h.MatchId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TournamentConfiguration : IEntityTypeConfiguration<Tournament>
{
    public void Configure(EntityTypeBuilder<Tournament> builder)
    {
        builder.ToTable("Tournaments");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Title).HasMaxLength(120).IsRequired();
        builder.Property(t => t.Game).HasMaxLength(40).IsRequired();
        builder.Property(t => t.Format).HasConversion<string>().HasMaxLength(30);
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.PrizeDescription).HasMaxLength(500);
        builder.Property(t => t.SponsorName).HasMaxLength(120);
        builder.Property(t => t.Rules).HasMaxLength(8000);
        builder.Property(t => t.Schedule).HasMaxLength(4000);
        builder.Property(t => t.City).HasMaxLength(40);
        builder.HasIndex(t => new { t.Status, t.StartsAt });
        builder.HasIndex(t => t.Game);
        // Prompt 4 (Founders Cup): nullable or defaulted, additive.
        builder.Property(t => t.Platform).HasMaxLength(20);
        builder.Property(t => t.PrizeBreakdown).HasMaxLength(1000);
        builder.Property(t => t.CommunityLink).HasMaxLength(300);
        builder.Property(t => t.SponsorLogoUrl).HasMaxLength(500);
        builder.Property(t => t.SponsorLogoPublicId).HasMaxLength(200);
        builder.Property(t => t.IsFeatured).HasDefaultValue(false);
        // One featured tournament at a time, enforced by the database as well as the service.
        builder.HasIndex(t => t.IsFeatured).IsUnique().HasFilter("[IsFeatured] = 1").HasDatabaseName("UX_Tournaments_Featured");
        builder.ToTable(t => t.HasCheckConstraint("CK_Tournaments_Capacity", "[RegisteredCount] >= 0 AND [RegisteredCount] <= [Capacity]"));
        // Prompt 6 (tournament engine): defaults keep rows written before it valid.
        builder.Ignore(t => t.Stage);
        builder.Property(t => t.EntryType).HasConversion<string>().HasMaxLength(10).HasDefaultValue(EntryType.Solo);
        builder.Property(t => t.TeamSize).HasDefaultValue(1);
        builder.Property(t => t.CheckInWindowMinutes).HasDefaultValue(30);
        builder.Property(t => t.ResponseWindowMinutes).HasDefaultValue(30);
        builder.Property(t => t.NoShowWindowMinutes).HasDefaultValue(15);
        // No model default for BracketReset: a "true" default would make EF drop an explicit false. The
        // migration sets the column default for existing rows instead.
        builder.Property(t => t.GroupSize).HasDefaultValue(4);
        builder.Property(t => t.GroupAdvance).HasDefaultValue(2);
        builder.Property(t => t.CancelReason).HasMaxLength(300);
        builder.HasIndex(t => t.OrganisationId);
        builder.HasOne<Organisation>().WithMany().HasForeignKey(t => t.OrganisationId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TournamentPlacementConfiguration : IEntityTypeConfiguration<TournamentPlacement>
{
    public void Configure(EntityTypeBuilder<TournamentPlacement> builder)
    {
        builder.ToTable("TournamentPlacements");
        builder.HasKey(p => new { p.TournamentId, p.Place });
        builder.HasIndex(p => p.UserId);
        builder.HasOne<Tournament>().WithMany().HasForeignKey(p => p.TournamentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.ToTable(t => t.HasCheckConstraint("CK_TournamentPlacements_Place", "[Place] BETWEEN 1 AND 3"));
    }
}

public class TournamentRegistrationConfiguration : IEntityTypeConfiguration<TournamentRegistration>
{
    public void Configure(EntityTypeBuilder<TournamentRegistration> builder)
    {
        builder.ToTable("TournamentRegistrations");
        builder.HasKey(r => new { r.TournamentId, r.UserId });
        builder.HasIndex(r => r.UserId);
        builder.HasOne<Tournament>().WithMany().HasForeignKey(r => r.TournamentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class MatchConfiguration : IEntityTypeConfiguration<Match>
{
    public void Configure(EntityTypeBuilder<Match> builder)
    {
        builder.ToTable("Matches");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Game).HasMaxLength(40).IsRequired();
        builder.Property(m => m.EvidenceUrl).HasMaxLength(500);
        builder.Property(m => m.Note).HasMaxLength(500);
        builder.Ignore(m => m.IsReversal);
        builder.HasIndex(m => m.PlayerAId);
        builder.HasIndex(m => m.PlayerBId);
        builder.HasIndex(m => new { m.TournamentId, m.PlayedAt });
        // A match can be reversed once.
        builder.HasIndex(m => m.ReversesMatchId).IsUnique().HasFilter("[ReversesMatchId] IS NOT NULL");
        builder.HasOne<Tournament>().WithMany().HasForeignKey(m => m.TournamentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.PlayerAId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.PlayerBId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Match>().WithMany().HasForeignKey(m => m.ReversesMatchId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> builder)
    {
        builder.ToTable("Teams");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Name).HasMaxLength(40).IsRequired();
        builder.Property(t => t.NameNormalized).HasMaxLength(40).IsRequired();
        builder.HasIndex(t => t.NameNormalized).IsUnique();
        builder.Property(t => t.Tag).HasMaxLength(6);
        builder.Property(t => t.Game).HasMaxLength(40);
        builder.HasMany(t => t.Members).WithOne().HasForeignKey(m => m.TeamId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TeamMemberConfiguration : IEntityTypeConfiguration<TeamMember>
{
    public void Configure(EntityTypeBuilder<TeamMember> builder)
    {
        builder.ToTable("TeamMembers");
        builder.HasKey(m => new { m.TeamId, m.UserId });
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(m => m.UserId);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TeamInviteConfiguration : IEntityTypeConfiguration<TeamInvite>
{
    public void Configure(EntityTypeBuilder<TeamInvite> builder)
    {
        builder.ToTable("TeamInvites");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(i => new { i.InvitedUserId, i.Status });
        // One pending invite per team and person.
        builder.HasIndex(i => new { i.TeamId, i.InvitedUserId }).IsUnique().HasFilter("[Status] = 'Pending'");
        builder.HasOne<Team>().WithMany().HasForeignKey(i => i.TeamId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<User>().WithMany().HasForeignKey(i => i.InvitedUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class AchievementDefinitionConfiguration : IEntityTypeConfiguration<AchievementDefinition>
{
    public void Configure(EntityTypeBuilder<AchievementDefinition> builder)
    {
        builder.ToTable("AchievementDefinitions");
        builder.HasKey(a => a.Key);
        builder.Property(a => a.Key).HasMaxLength(40);
        builder.Property(a => a.Name).HasMaxLength(60).IsRequired();
        builder.Property(a => a.Description).HasMaxLength(200).IsRequired();
        builder.Property(a => a.Metric).HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.RewardDescription).HasMaxLength(120);
        builder.HasData(AchievementDefinition.Defaults.Select(a => new AchievementDefinition
        {
            Key = a.Key, Name = a.Name, Description = a.Description, Metric = a.Metric, Target = a.Target,
            RewardDescription = a.RewardDescription, SortOrder = a.SortOrder,
        }));
    }
}

public class UserAchievementConfiguration : IEntityTypeConfiguration<UserAchievement>
{
    public void Configure(EntityTypeBuilder<UserAchievement> builder)
    {
        builder.ToTable("UserAchievements");
        builder.HasKey(a => new { a.UserId, a.AchievementKey });
        builder.Property(a => a.AchievementKey).HasMaxLength(40);
        builder.Property(a => a.RewardStatus).HasMaxLength(20);
        builder.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AchievementDefinition>().WithMany().HasForeignKey(a => a.AchievementKey).OnDelete(DeleteBehavior.Restrict);
    }
}

public class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Type).HasMaxLength(40).IsRequired();
        builder.Property(n => n.Title).HasMaxLength(140).IsRequired();
        builder.Property(n => n.Body).HasMaxLength(500);
        builder.Property(n => n.Link).HasMaxLength(200);
        builder.HasIndex(n => new { n.UserId, n.CreatedAt });
        builder.HasIndex(n => new { n.UserId, n.ReadAt });
        builder.HasOne<User>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class ReferralConfiguration : IEntityTypeConfiguration<Referral>
{
    public void Configure(EntityTypeBuilder<Referral> builder)
    {
        builder.ToTable("Referrals");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Code).HasMaxLength(20).IsRequired();
        builder.Property(r => r.RewardStatus).HasMaxLength(20);
        // A person is referred at most once.
        builder.HasIndex(r => r.ReferredUserId).IsUnique();
        builder.HasIndex(r => new { r.ReferrerUserId, r.ConvertedAt });
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.ReferrerUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.ReferredUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("AuditLogs");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Action).HasMaxLength(60).IsRequired();
        builder.Property(a => a.EntityType).HasMaxLength(40).IsRequired();
        builder.Property(a => a.EntityId).HasMaxLength(64);
        builder.Property(a => a.Details).HasMaxLength(4000);
        builder.Property(a => a.Ip).HasMaxLength(64);
        builder.HasIndex(a => a.CreatedAt);
        builder.HasIndex(a => new { a.EntityType, a.EntityId });
    }
}

public class AppSettingConfiguration : IEntityTypeConfiguration<AppSetting>
{
    public void Configure(EntityTypeBuilder<AppSetting> builder)
    {
        builder.ToTable("AppSettings");
        builder.HasKey(s => s.Key);
        builder.Property(s => s.Key).HasMaxLength(80);
        builder.Property(s => s.Value).HasMaxLength(1000).IsRequired();
        builder.HasData(new AppSetting
        {
            Key = AppSetting.FoundingMembersLimit,
            Value = AppSetting.FoundingMembersDefaultLimit.ToString(),
            UpdatedAt = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc),
        });
    }
}

public class AiUsageConfiguration : IEntityTypeConfiguration<AiUsage>
{
    public void Configure(EntityTypeBuilder<AiUsage> builder)
    {
        builder.ToTable("AiUsage");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Feature).HasMaxLength(60).IsRequired();
        builder.Property(a => a.Model).HasMaxLength(80);
        builder.Property(a => a.CostUsd).HasPrecision(18, 6);
        builder.HasIndex(a => new { a.Feature, a.CreatedAt });
    }
}

public class AiBudgetConfiguration : IEntityTypeConfiguration<AiBudget>
{
    public void Configure(EntityTypeBuilder<AiBudget> builder)
    {
        builder.ToTable("AiBudgets");
        builder.HasKey(a => a.Feature);
        builder.Property(a => a.Feature).HasMaxLength(60);
        builder.Property(a => a.MonthlyLimitUsd).HasPrecision(18, 2);
    }
}

public class SmsDeliveryEventConfiguration : IEntityTypeConfiguration<SmsDeliveryEvent>
{
    public void Configure(EntityTypeBuilder<SmsDeliveryEvent> builder)
    {
        builder.ToTable("SmsDeliveryEvents");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Provider).HasMaxLength(20).IsRequired();
        builder.Property(e => e.MessageId).HasMaxLength(100).IsRequired();
        builder.Property(e => e.Status).HasMaxLength(60).IsRequired();
        // Webhook retries of the same report are stored once.
        builder.HasIndex(e => new { e.Provider, e.MessageId, e.Status }).IsUnique();
    }
}
