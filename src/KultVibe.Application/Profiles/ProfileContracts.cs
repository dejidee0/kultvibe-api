using KultVibe.Application.Compete;
using KultVibe.Application.Common;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Application.Profiles;

/// <summary>Public profile by handle. No email, phone or anything private.</summary>
public sealed class PublicProfileDto
{
    public string Handle { get; init; } = string.Empty;
    public string UserType { get; init; } = string.Empty;
    public string? AvatarUrl { get; init; }
    public string? Bio { get; init; }
    public string? Region { get; init; }
    public string? City { get; init; }
    public string? MainGame { get; init; }
    public string[] Games { get; init; } = Array.Empty<string>();
    public bool IsFoundingMember { get; init; }
    public int? FoundingNumber { get; init; }
    public DateTime JoinedAt { get; init; }
    public RankSummaryDto Overall { get; init; } = new();
    public GameRatingDto[] Ratings { get; init; } = Array.Empty<GameRatingDto>();
    public StreakDto Streak { get; init; } = new();
    public AchievementDto[] Achievements { get; init; } = Array.Empty<AchievementDto>();
    public MatchSummaryDto[] RecentMatches { get; init; } = Array.Empty<MatchSummaryDto>();
    public TeamSummaryDto[] Teams { get; init; } = Array.Empty<TeamSummaryDto>();
    /// <summary>Podium finishes (newest first).</summary>
    public Compete.PlayerPlacementDto[] Placements { get; init; } = Array.Empty<Compete.PlayerPlacementDto>();
}

/// <summary>Short form used wherever a handle appears (leaderboards, rosters, search).</summary>
public sealed class PlayerRefDto
{
    public string? Handle { get; init; }
    public string? AvatarUrl { get; init; }
    public bool IsFoundingMember { get; init; }
    public int? FoundingNumber { get; init; }
}

public interface IProfileService
{
    Task<PublicProfileDto> GetPublicAsync(string handle, CancellationToken ct = default);
}

/// <summary>Signed parameters for a direct browser upload to Cloudinary.</summary>
public sealed class AvatarUploadSignatureDto
{
    public string UploadUrl { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public long Timestamp { get; init; }
    public string Signature { get; init; } = string.Empty;
    public string Folder { get; init; } = string.Empty;
    public string PublicId { get; init; } = string.Empty;
    public string AllowedFormats { get; init; } = string.Empty;
    public long MaxBytes { get; init; }
    /// <summary>Signed incoming transformation (strips EXIF). Send it as the "transformation" form field when present.</summary>
    public string? Transformation { get; init; }
}

public sealed class ConfirmAvatarRequest
{
    public string PublicId { get; init; } = string.Empty;
}

public interface IAvatarService
{
    bool IsConfigured { get; }
    Task<AvatarUploadSignatureDto> CreateSignatureAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Checks the uploaded file (format, size, owner folder) with Cloudinary, then saves it.</summary>
    Task<string> ConfirmAsync(Guid userId, ConfirmAvatarRequest request, CancellationToken ct = default);
    Task RemoveAsync(Guid userId, CancellationToken ct = default);
}

public interface IAccountDataService
{
    /// <summary>Everything we hold about the user, as one JSON document.</summary>
    Task<object> ExportAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Soft-deletes and anonymises personal fields. Match, ledger and audit references stay.</summary>
    Task DeleteAsync(Guid userId, CancellationToken ct = default);
}

public sealed class SearchResultDto
{
    public PlayerSearchItem[] Players { get; init; } = Array.Empty<PlayerSearchItem>();
    public PlayerSearchItem[] Creators { get; init; } = Array.Empty<PlayerSearchItem>();
    public TournamentListItemDto[] Tournaments { get; init; } = Array.Empty<TournamentListItemDto>();
    public int Page { get; init; }
    public int PageSize { get; init; }
}

public sealed class PlayerSearchItem
{
    public string Handle { get; init; } = string.Empty;
    public string? AvatarUrl { get; init; }
    public string? City { get; init; }
    public string? MainGame { get; init; }
    public string Tier { get; init; } = string.Empty;
    public bool IsFoundingMember { get; init; }
    public int? FoundingNumber { get; init; }
}

public interface ISearchService
{
    /// <summary><paramref name="type"/>: all, players, creators or tournaments.</summary>
    Task<SearchResultDto> SearchAsync(string query, string? type, PageQuery page, CancellationToken ct = default);
}

// ---- Teams ----

public sealed class CreateTeamRequest
{
    public string Name { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string? Game { get; init; }
}

public sealed class InviteToTeamRequest
{
    public string Handle { get; init; } = string.Empty;
}

public sealed class TeamSummaryDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string? Game { get; init; }
    public int MemberCount { get; init; }
}

public sealed class TeamMemberDto
{
    public PlayerRefDto Player { get; init; } = new();
    public string Role { get; init; } = string.Empty;
    public DateTime JoinedAt { get; init; }
}

public sealed class TeamDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string? Game { get; init; }
    public string? OwnerHandle { get; init; }
    public TeamMemberDto[] Members { get; init; } = Array.Empty<TeamMemberDto>();
    public TeamInviteDto[] PendingInvites { get; init; } = Array.Empty<TeamInviteDto>();
    public DateTime CreatedAt { get; init; }
}

public sealed class TeamInviteDto
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public string TeamName { get; init; } = string.Empty;
    public string? InvitedHandle { get; init; }
    public string? InvitedByHandle { get; init; }
    public string Status { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
}

public interface ITeamService
{
    Task<TeamDto> CreateAsync(Guid userId, CreateTeamRequest request, CancellationToken ct = default);
    /// <summary>Pending invites are included only when the caller is on the team.</summary>
    Task<TeamDto> GetAsync(Guid teamId, Guid? callerId, CancellationToken ct = default);
    Task<TeamSummaryDto[]> ForUserAsync(Guid userId, CancellationToken ct = default);
    Task<TeamInviteDto> InviteAsync(Guid userId, Guid teamId, InviteToTeamRequest request, CancellationToken ct = default);
    Task<TeamInviteDto[]> MyInvitesAsync(Guid userId, CancellationToken ct = default);
    Task<TeamDto> RespondAsync(Guid userId, Guid inviteId, bool accept, CancellationToken ct = default);
    Task LeaveAsync(Guid userId, Guid teamId, CancellationToken ct = default);
}

// ---- Achievements ----

public sealed class AchievementDto
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int Progress { get; init; }
    public int Target { get; init; }
    public bool Completed { get; init; }
    public DateTime? CompletedAt { get; init; }
    public string? RewardDescription { get; init; }
    /// <summary>Always "Pending" in Phase 2 (no credits).</summary>
    public string RewardStatus { get; init; } = "Pending";
}

public interface IAchievementService
{
    Task<AchievementDto[]> ForUserAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Records newly completed achievements and notifies the user.</summary>
    Task EvaluateAsync(Guid userId, CancellationToken ct = default);
    /// <summary>
    /// Records newly completed achievements for several users inside the caller's transaction (metrics in a
    /// few batched queries) without notifying. The caller publishes the returned <see cref="AchievementUnlocked"/>
    /// events after it commits.
    /// </summary>
    Task<IReadOnlyList<AchievementUnlocked>> RecordAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);
    /// <summary>As above, checking only achievements measured by <paramref name="metrics"/> (what the caller's change can move).</summary>
    Task<IReadOnlyList<AchievementUnlocked>> RecordAsync(IReadOnlyCollection<Guid> userIds, IReadOnlyCollection<KultVibe.Domain.Profiles.AchievementMetric> metrics, CancellationToken ct = default);
    /// <summary>After an admin correction: removes the given achievements if the user no longer qualifies.</summary>
    Task RevokeUnearnedAsync(Guid userId, IReadOnlyCollection<string> keys, CancellationToken ct = default);
}

/// <summary>An achievement recorded inside another module's transaction; its notification follows the commit.</summary>
public sealed record AchievementUnlocked(Guid UserId, string Key, string Name, string Description);

// ---- Referrals ----

public sealed class ReferralSummaryDto
{
    public string Code { get; init; } = string.Empty;
    public int Signups { get; init; }
    public int Converted { get; init; }
    /// <summary>Always "Pending" in Phase 2 (no credits).</summary>
    public string RewardStatus { get; init; } = "Pending";
    public ReferralItemDto[] Recent { get; init; } = Array.Empty<ReferralItemDto>();
}

public sealed class ReferralItemDto
{
    public string? Handle { get; init; }
    public DateTime JoinedAt { get; init; }
    public bool Converted { get; init; }
}

public sealed class RecruiterDto
{
    public int Position { get; init; }
    public PlayerRefDto Player { get; init; } = new();
    public int Converted { get; init; }
}

public interface IReferralService
{
    Task<ReferralSummaryDto> GetMineAsync(Guid userId, CancellationToken ct = default);
    Task<PagedResult<RecruiterDto>> TopRecruitersAsync(PageQuery page, CancellationToken ct = default);
}

// ---- Notifications ----

public sealed class NotificationDto
{
    public Guid Id { get; init; }
    public string Type { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Body { get; init; }
    public string? Link { get; init; }
    public bool Read { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class UnreadCountDto
{
    public int Unread { get; init; }
}

public interface INotificationService
{
    /// <summary>Stores an in-app notification, pushes NotificationReceived, and optionally emails it.</summary>
    Task NotifyAsync(Guid userId, string type, string title, string? body, string? link, bool email = false, CancellationToken ct = default);
    /// <summary>In-app notification plus the J9 match email.</summary>
    Task NotifyMatchAsync(Guid userId, string type, string title, string? body, string link, Common.MatchEmailCard card, CancellationToken ct = default)
        => NotifyAsync(userId, type, title, body, link, true, ct);
    Task<PagedResult<NotificationDto>> ListAsync(Guid userId, bool unreadOnly, PageQuery page, CancellationToken ct = default);
    Task<int> UnreadCountAsync(Guid userId, CancellationToken ct = default);
    Task MarkReadAsync(Guid userId, Guid id, CancellationToken ct = default);
    Task MarkAllReadAsync(Guid userId, CancellationToken ct = default);
    Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default);
    Task ClearAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>Groups of achievement metrics a change can move, for <see cref="IAchievementService.RecordAsync(IReadOnlyCollection{Guid}, IReadOnlyCollection{KultVibe.Domain.Profiles.AchievementMetric}, CancellationToken)"/>.</summary>
public static class AchievementMetrics
{
    /// <summary>Moved by a decided match (result rows written).</summary>
    public static readonly IReadOnlyCollection<KultVibe.Domain.Profiles.AchievementMetric> Matches =
        new[] { KultVibe.Domain.Profiles.AchievementMetric.MatchesPlayed, KultVibe.Domain.Profiles.AchievementMetric.MatchesWon, KultVibe.Domain.Profiles.AchievementMetric.StreakDays };

    /// <summary>Moved by final placings.</summary>
    public static readonly IReadOnlyCollection<KultVibe.Domain.Profiles.AchievementMetric> Placements =
        new[] { KultVibe.Domain.Profiles.AchievementMetric.TournamentPodiums, KultVibe.Domain.Profiles.AchievementMetric.TournamentWins, KultVibe.Domain.Profiles.AchievementMetric.FoundersCupWins };
}
