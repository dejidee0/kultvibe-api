using KultVibe.Domain.Common;

namespace KultVibe.Domain.Profiles;

/// <summary>Allowed values for profile fields that drive leaderboards.</summary>
public static class ProfileValues
{
    public static readonly string[] Cities = { "Lagos", "Abuja", "Port Harcourt", "Ibadan", "Other" };

    /// <summary>Nigeria's six geopolitical zones.</summary>
    public static readonly string[] Regions = { "North Central", "North East", "North West", "South East", "South South", "South West" };

    public static string? Canonical(string? value, IEnumerable<string> allowed)
        => value is null ? null : allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase));
}

public class Team : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public string NameNormalized { get; set; } = string.Empty;
    public string? Tag { get; set; }
    public string? Game { get; set; }
    public Guid OwnerUserId { get; set; }
    public List<TeamMember> Members { get; set; } = new();
}

public enum TeamRole
{
    Captain = 1,
    Member = 2,
}

public class TeamMember
{
    public Guid TeamId { get; set; }
    public Guid UserId { get; set; }
    public TeamRole Role { get; set; } = TeamRole.Member;
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
}

public enum InviteStatus
{
    Pending = 1,
    Accepted = 2,
    Declined = 3,
    Cancelled = 4,
}

public class TeamInvite : BaseEntity
{
    public Guid TeamId { get; set; }
    public Guid InvitedUserId { get; set; }
    public Guid InvitedByUserId { get; set; }
    public InviteStatus Status { get; set; } = InviteStatus.Pending;
    public DateTime? RespondedAt { get; set; }
}

/// <summary>What an achievement counts.</summary>
public enum AchievementMetric
{
    MatchesPlayed = 1,
    MatchesWon = 2,
    StreakDays = 3,
    TournamentsJoined = 4,
    Referrals = 5,
}

/// <summary>An achievement anyone can earn. Rewards are described but pending: no credits in Phase 2.</summary>
public class AchievementDefinition
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public AchievementMetric Metric { get; set; }
    public int Target { get; set; }
    public string? RewardDescription { get; set; }
    public int SortOrder { get; set; }

    public static readonly AchievementDefinition[] Defaults =
    {
        new() { Key = "first-match", Name = "First Blood", Description = "Play your first recorded match.", Metric = AchievementMetric.MatchesPlayed, Target = 1, RewardDescription = "Profile badge", SortOrder = 1 },
        new() { Key = "first-win", Name = "On The Board", Description = "Win a recorded match.", Metric = AchievementMetric.MatchesWon, Target = 1, RewardDescription = "Profile badge", SortOrder = 2 },
        new() { Key = "ten-wins", Name = "Ten Down", Description = "Win 10 recorded matches.", Metric = AchievementMetric.MatchesWon, Target = 10, RewardDescription = "Profile badge", SortOrder = 3 },
        new() { Key = "streak-3", Name = "Warming Up", Description = "Play on 3 days in a row.", Metric = AchievementMetric.StreakDays, Target = 3, RewardDescription = "Profile badge", SortOrder = 4 },
        new() { Key = "streak-7", Name = "Week Locked", Description = "Play on 7 days in a row.", Metric = AchievementMetric.StreakDays, Target = 7, RewardDescription = "Profile badge", SortOrder = 5 },
        new() { Key = "first-tournament", Name = "Entered The Arena", Description = "Register for a tournament.", Metric = AchievementMetric.TournamentsJoined, Target = 1, RewardDescription = "Profile badge", SortOrder = 6 },
        new() { Key = "recruiter-5", Name = "Squad Builder", Description = "Bring 5 friends who verify their accounts.", Metric = AchievementMetric.Referrals, Target = 5, RewardDescription = "Reward pending", SortOrder = 7 },
    };
}

public class UserAchievement
{
    public Guid UserId { get; set; }
    public string AchievementKey { get; set; } = string.Empty;
    public DateTime CompletedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Phase 2 never pays rewards; this stays "Pending".</summary>
    public string RewardStatus { get; set; } = "Pending";
}

public class Notification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    /// <summary>For example MatchConfirmed, TournamentReminder, TeamInvite, Achievement, Referral.</summary>
    public string Type { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Body { get; set; }
    /// <summary>Relative frontend path, for example /dashboard/rank.</summary>
    public string? Link { get; set; }
    public DateTime? ReadAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One person brought in by another. Converted when the new account is verified.</summary>
public class Referral
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ReferrerUserId { get; set; }
    public Guid ReferredUserId { get; set; }
    public string Code { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ConvertedAt { get; set; }
    /// <summary>Phase 2 never pays rewards; this stays "Pending".</summary>
    public string RewardStatus { get; set; } = "Pending";
}
