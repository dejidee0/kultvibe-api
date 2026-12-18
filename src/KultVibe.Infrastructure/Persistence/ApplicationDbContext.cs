using KultVibe.Domain.Common;
using KultVibe.Domain.Entities;
using KultVibe.Domain.Identity;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Persistence;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }

    public DbSet<WaitlistEntry> WaitlistEntries => Set<WaitlistEntry>();

    // Identity module (Phase 2)
    public DbSet<User> Users => Set<User>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();
    public DbSet<OAuthFlow> OAuthFlows => Set<OAuthFlow>();
    // Prompt 5: admin and referee MFA
    public DbSet<UserMfa> UserMfa => Set<UserMfa>();
    public DbSet<MfaRecoveryCode> MfaRecoveryCodes => Set<MfaRecoveryCode>();

    // Profiles, Compete, Notifications, Admin and AI modules (Phase 2, Prompt 3)
    public DbSet<KultVibe.Domain.Compete.RankThreshold> RankThresholds => Set<KultVibe.Domain.Compete.RankThreshold>();
    public DbSet<KultVibe.Domain.Compete.PlayerRating> PlayerRatings => Set<KultVibe.Domain.Compete.PlayerRating>();
    public DbSet<KultVibe.Domain.Compete.EloHistory> EloHistory => Set<KultVibe.Domain.Compete.EloHistory>();
    public DbSet<KultVibe.Domain.Compete.Tournament> Tournaments => Set<KultVibe.Domain.Compete.Tournament>();
    public DbSet<KultVibe.Domain.Compete.TournamentRegistration> TournamentRegistrations => Set<KultVibe.Domain.Compete.TournamentRegistration>();
    public DbSet<KultVibe.Domain.Compete.TournamentPlacement> TournamentPlacements => Set<KultVibe.Domain.Compete.TournamentPlacement>();
    public DbSet<KultVibe.Domain.Compete.Match> Matches => Set<KultVibe.Domain.Compete.Match>();
    public DbSet<KultVibe.Domain.Profiles.Team> Teams => Set<KultVibe.Domain.Profiles.Team>();
    public DbSet<KultVibe.Domain.Profiles.TeamMember> TeamMembers => Set<KultVibe.Domain.Profiles.TeamMember>();
    public DbSet<KultVibe.Domain.Profiles.TeamInvite> TeamInvites => Set<KultVibe.Domain.Profiles.TeamInvite>();
    public DbSet<KultVibe.Domain.Profiles.AchievementDefinition> AchievementDefinitions => Set<KultVibe.Domain.Profiles.AchievementDefinition>();
    public DbSet<KultVibe.Domain.Profiles.UserAchievement> UserAchievements => Set<KultVibe.Domain.Profiles.UserAchievement>();
    public DbSet<KultVibe.Domain.Profiles.Notification> Notifications => Set<KultVibe.Domain.Profiles.Notification>();
    public DbSet<KultVibe.Domain.Profiles.Referral> Referrals => Set<KultVibe.Domain.Profiles.Referral>();
    public DbSet<KultVibe.Domain.Admin.AuditLog> AuditLogs => Set<KultVibe.Domain.Admin.AuditLog>();
    public DbSet<KultVibe.Domain.Admin.AppSetting> AppSettings => Set<KultVibe.Domain.Admin.AppSetting>();
    public DbSet<KultVibe.Domain.Admin.AiUsage> AiUsage => Set<KultVibe.Domain.Admin.AiUsage>();
    public DbSet<KultVibe.Domain.Admin.AiBudget> AiBudgets => Set<KultVibe.Domain.Admin.AiBudget>();
    public DbSet<KultVibe.Domain.Admin.SmsDeliveryEvent> SmsDeliveryEvents => Set<KultVibe.Domain.Admin.SmsDeliveryEvent>();

    // Tournament engine (Phase 3, Prompt 6)
    public DbSet<KultVibe.Domain.Compete.Organisation> Organisations => Set<KultVibe.Domain.Compete.Organisation>();
    public DbSet<KultVibe.Domain.Compete.OrganisationMember> OrganisationMembers => Set<KultVibe.Domain.Compete.OrganisationMember>();
    public DbSet<KultVibe.Domain.Compete.RefereeScope> RefereeScopes => Set<KultVibe.Domain.Compete.RefereeScope>();
    public DbSet<KultVibe.Domain.Compete.TournamentEntry> TournamentEntries => Set<KultVibe.Domain.Compete.TournamentEntry>();
    public DbSet<KultVibe.Domain.Compete.TournamentEntryMember> TournamentEntryMembers => Set<KultVibe.Domain.Compete.TournamentEntryMember>();
    public DbSet<KultVibe.Domain.Compete.TournamentMatch> TournamentMatches => Set<KultVibe.Domain.Compete.TournamentMatch>();
    public DbSet<KultVibe.Domain.Compete.MatchSubmission> MatchSubmissions => Set<KultVibe.Domain.Compete.MatchSubmission>();
    public DbSet<KultVibe.Domain.Compete.MatchEvidence> MatchEvidence => Set<KultVibe.Domain.Compete.MatchEvidence>();
    public DbSet<KultVibe.Domain.Compete.MatchFlag> MatchFlags => Set<KultVibe.Domain.Compete.MatchFlag>();
    public DbSet<KultVibe.Domain.Compete.Dispute> Disputes => Set<KultVibe.Domain.Compete.Dispute>();

    // Phase 3+: Transactions, ...
    // Each phase adds its DbSets here plus a matching IEntityTypeConfiguration in Persistence/Configurations.

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }

    public override int SaveChanges()
    {
        UpdateTimestamps();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        UpdateTimestamps();
        return base.SaveChangesAsync(cancellationToken);
    }

    private void UpdateTimestamps()
    {
        foreach (var entry in ChangeTracker.Entries<BaseEntity>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = DateTime.UtcNow;
            }
        }
    }
}
