using KultVibe.Application.Common;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Application.Compete;

public sealed class RankSummaryDto
{
    public string Tier { get; init; } = "Gravel";
    public string Label { get; init; } = "Gravel";
    public int Elo { get; init; }
    public string? NextTier { get; init; }
    public int? NextTierMinElo { get; init; }
}

public sealed class GameRatingDto
{
    public string Game { get; init; } = string.Empty;
    public int Elo { get; init; }
    public string Tier { get; init; } = string.Empty;
    public string TierLabel { get; init; } = string.Empty;
    public int Wins { get; init; }
    public int Losses { get; init; }
    public string? NextTier { get; init; }
    public int? NextTierMinElo { get; init; }
}

public sealed class EloHistoryDto
{
    public string Game { get; init; } = string.Empty;
    public Guid MatchId { get; init; }
    public int Before { get; init; }
    public int After { get; init; }
    public int Delta { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class StreakDto
{
    public int Current { get; init; }
    public int Longest { get; init; }
    public bool PlayedToday { get; init; }
}

public sealed class MyRanksDto
{
    public RankSummaryDto Overall { get; init; } = new();
    public GameRatingDto[] Ratings { get; init; } = Array.Empty<GameRatingDto>();
    public EloHistoryDto[] History { get; init; } = Array.Empty<EloHistoryDto>();
    public StreakDto Streak { get; init; } = new();
    public RankTierDto[] Tiers { get; init; } = Array.Empty<RankTierDto>();
}

public sealed class RankTierDto
{
    public string Tier { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public int MinElo { get; init; }
}

public interface IRankService
{
    Task<MyRanksDto> ForUserAsync(Guid userId, CancellationToken ct = default);
    Task<StreakDto> StreakAsync(Guid userId, CancellationToken ct = default);
    Task<RankTierDto[]> TiersAsync(CancellationToken ct = default);
}

// ---- Leaderboards ----

public sealed class LeaderboardQuery
{
    /// <summary>global, region or city.</summary>
    public string? Scope { get; init; }
    public string? Region { get; init; }
    public string? City { get; init; }
    /// <summary>weekly, monthly or all.</summary>
    public string? Period { get; init; }
    public string? Game { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

public sealed class LeaderboardRowDto
{
    public int Position { get; init; }
    public PlayerRefDto Player { get; init; } = new();
    public string? City { get; init; }
    public string? Game { get; init; }
    public int Elo { get; init; }
    public string Tier { get; init; } = string.Empty;
    /// <summary>ELO gained in the period (weekly and monthly boards); null for all-time.</summary>
    public int? PeriodGain { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
}

public sealed class CityRivalryRowDto
{
    public int Position { get; init; }
    public string City { get; init; } = string.Empty;
    /// <summary>Sum of ELO gains (positive changes) by players from the city this week.</summary>
    public int EloGained { get; init; }
    public int Players { get; init; }
}

public sealed class CityRivalryDto
{
    public DateTime WeekStartsAt { get; init; }
    public CityRivalryRowDto[] Cities { get; init; } = Array.Empty<CityRivalryRowDto>();
}

public interface ILeaderboardService
{
    Task<PagedResult<LeaderboardRowDto>> GetAsync(LeaderboardQuery query, CancellationToken ct = default);
    Task<CityRivalryDto> CityRivalryAsync(CancellationToken ct = default);
}

// ---- Tournaments ----

public sealed class TournamentFilter
{
    public string? Game { get; init; }
    public string? Format { get; init; }
    /// <summary>open, upcoming (published, registration closed, check-in or live), live, completed, all. Default upcoming.</summary>
    public string? Status { get; init; }
    public string? City { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public sealed class TournamentListItemDto
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int Capacity { get; init; }
    public int RegisteredCount { get; init; }
    public DateTime RegistrationDeadline { get; init; }
    public DateTime StartsAt { get; init; }
    public int? MinElo { get; init; }
    public string? PrizeDescription { get; init; }
    public string? SponsorName { get; init; }
    public string? City { get; init; }
    public bool RegistrationOpen { get; init; }
    public string? Platform { get; init; }
    public DateTime? CheckInAt { get; init; }
    public string[] PrizeBreakdown { get; init; } = Array.Empty<string>();
    public string? SponsorLogoUrl { get; init; }
    public bool IsFeatured { get; init; }
    public int SpotsLeft { get; init; }
    // Prompt 6 (tournament engine), additive.
    /// <summary>Draft, Published, RegistrationClosed, CheckIn, Live, Completed or Cancelled.</summary>
    public string Stage { get; init; } = string.Empty;
    public string? OrganisationName { get; init; }
    public string? OrganisationSlug { get; init; }
    /// <summary>Solo or Squad.</summary>
    public string EntryType { get; init; } = "Solo";
    public int TeamSize { get; init; } = 1;
    public int CheckInWindowMinutes { get; init; }
    public int ResponseWindowMinutes { get; init; }
    /// <summary>When check-in opens (start minus the check-in window).</summary>
    public DateTime CheckInOpensAt { get; init; }
    public string? ChampionName { get; init; }
    public bool PrizePaid { get; init; }
}

public sealed class TournamentDetailDto
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int Capacity { get; init; }
    public int RegisteredCount { get; init; }
    public DateTime RegistrationDeadline { get; init; }
    public DateTime StartsAt { get; init; }
    public int? MinElo { get; init; }
    public string? PrizeDescription { get; init; }
    public string? SponsorName { get; init; }
    public string? Rules { get; init; }
    public string? Schedule { get; init; }
    public string? City { get; init; }
    public bool RegistrationOpen { get; init; }
    /// <summary>Null when the caller is not signed in.</summary>
    public bool? IsRegistered { get; init; }
    public PlayerRefDto[] Players { get; init; } = Array.Empty<PlayerRefDto>();
    public MatchSummaryDto[] Matches { get; init; } = Array.Empty<MatchSummaryDto>();
    public string? Platform { get; init; }
    public DateTime? CheckInAt { get; init; }
    /// <summary>Prize lines ("1st: ₦500,000").</summary>
    public string[] PrizeBreakdown { get; init; } = Array.Empty<string>();
    /// <summary>Group link: only for registered players and admins, null for everyone else.</summary>
    public string? CommunityLink { get; init; }
    /// <summary>True when a link exists, so the page can say "register to see the group link".</summary>
    public bool HasCommunityLink { get; init; }
    public string? SponsorLogoUrl { get; init; }
    public bool IsFeatured { get; init; }
    public int SpotsLeft { get; init; }
    /// <summary>1st, 2nd and 3rd once an admin marks the winners; empty before.</summary>
    public TournamentPlacementDto[] Placements { get; init; } = Array.Empty<TournamentPlacementDto>();
    // Prompt 6 (tournament engine), additive.
    /// <summary>Draft, Published, RegistrationClosed, CheckIn, Live, Completed or Cancelled.</summary>
    public string Stage { get; init; } = string.Empty;
    public string? OrganisationName { get; init; }
    public string? OrganisationSlug { get; init; }
    /// <summary>Solo or Squad.</summary>
    public string EntryType { get; init; } = "Solo";
    public int TeamSize { get; init; } = 1;
    public int CheckInWindowMinutes { get; init; }
    public int ResponseWindowMinutes { get; init; }
    public int NoShowWindowMinutes { get; init; }
    public bool BracketReset { get; init; }
    public int GroupSize { get; init; }
    public int GroupAdvance { get; init; }
    /// <summary>When check-in opens (start minus the check-in window).</summary>
    public DateTime CheckInOpensAt { get; init; }
    public string? ChampionName { get; init; }
    public bool PrizePaid { get; init; }
    /// <summary>The signed-in viewer's entry (solo or their squad), or null.</summary>
    public EntryRefDto? MyEntry { get; init; }
    /// <summary>True while check-in is open and the viewer (solo player or squad captain) has not checked in.</summary>
    public bool CanCheckIn { get; init; }
    public int CheckedInCount { get; init; }
}

public sealed class SaveTournamentRequest
{
    public string Title { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public int Capacity { get; init; }
    public DateTime RegistrationDeadline { get; init; }
    public DateTime StartsAt { get; init; }
    public int? MinElo { get; init; }
    public string? PrizeDescription { get; init; }
    public string? SponsorName { get; init; }
    public string? Rules { get; init; }
    public string? Schedule { get; init; }
    public string? City { get; init; }
    /// <summary>Only on update: Open, InProgress, Completed or Cancelled.</summary>
    public string? Status { get; init; }
    /// <summary>Mobile, Console or PC.</summary>
    public string? Platform { get; init; }
    public DateTime? CheckInAt { get; init; }
    /// <summary>One prize per line, up to 10 lines.</summary>
    public string[]? PrizeBreakdown { get; init; }
    /// <summary>https link to a WhatsApp group (chat.whatsapp.com) or Discord invite (discord.gg / discord.com).</summary>
    public string? CommunityLink { get; init; }
    /// <summary>Featuring one tournament un-features the previous one.</summary>
    public bool IsFeatured { get; init; }
}

public sealed class TournamentPlacementDto
{
    public int Place { get; init; }
    public PlayerRefDto Player { get; init; } = new();
}

/// <summary>Admin "Mark winner": 1st is required; 2nd and 3rd optional. Each must be a registered player.</summary>
public sealed class MarkPlacesRequest
{
    public string FirstHandle { get; init; } = string.Empty;
    public string? SecondHandle { get; init; }
    public string? ThirdHandle { get; init; }
}

/// <summary>A podium finish on a player's profile.</summary>
public sealed class PlayerPlacementDto
{
    public Guid TournamentId { get; init; }
    public string TournamentTitle { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public int Place { get; init; }
    public DateTime AwardedAt { get; init; }
}

public sealed class SponsorLogoConfirmRequest
{
    public string PublicId { get; init; } = string.Empty;
}

public interface ISponsorLogoService
{
    Task<Profiles.AvatarUploadSignatureDto> CreateSignatureAsync(Guid tournamentId, CancellationToken ct = default);
    Task<TournamentDetailDto> ConfirmAsync(Guid tournamentId, SponsorLogoConfirmRequest request, AdminActor actor, CancellationToken ct = default);
    Task<TournamentDetailDto> RemoveAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
}

public sealed class MyTournamentDto
{
    public TournamentListItemDto Tournament { get; init; } = new();
    public DateTime RegisteredAt { get; init; }
    // Prompt 6, additive.
    public Guid? EntryId { get; init; }
    public string? EntryStatus { get; init; }
    public bool CheckedIn { get; init; }
    /// <summary>Check-in is open now and this player (solo, or squad captain) can check in.</summary>
    public bool CanCheckIn { get; init; }
    public MyMatchDto? NextMatch { get; init; }
}

public interface ITournamentService
{
    Task<PagedResult<TournamentListItemDto>> ListAsync(TournamentFilter filter, CancellationToken ct = default);
    Task<TournamentDetailDto> GetAsync(Guid id, Guid? viewerId, CancellationToken ct = default);
    Task<TournamentDetailDto> RegisterAsync(Guid id, Guid userId, CancellationToken ct = default);
    /// <summary>Prompt 6: squads register with a team (the captain picks the players).</summary>
    Task<TournamentDetailDto> RegisterEntryAsync(Guid id, Guid userId, RegisterEntryRequest? request, CancellationToken ct = default);
    Task WithdrawAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task<MyTournamentDto[]> ForUserAsync(Guid userId, CancellationToken ct = default);
    Task<TournamentDetailDto> CreateAsync(SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default);
    Task<TournamentDetailDto> UpdateAsync(Guid id, SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default);
    /// <summary>The featured tournament while it is open or in progress; null otherwise (the homepage hides the banner).</summary>
    Task<TournamentListItemDto?> FeaturedAsync(CancellationToken ct = default);
    /// <summary>Admin view: includes the group link.</summary>
    Task<TournamentDetailDto> GetForAdminAsync(Guid id, CancellationToken ct = default);
    Task<TournamentDetailDto> MarkPlacesAsync(Guid id, MarkPlacesRequest request, AdminActor actor, CancellationToken ct = default);
    /// <summary>CSV of registered players (handle, email, verified phone, city, registration time).</summary>
    Task<string> ExportRegistrationsCsvAsync(Guid id, AdminActor actor, CancellationToken ct = default);
    Task<PlayerPlacementDto[]> PlacementsForUserAsync(Guid userId, CancellationToken ct = default);
}

// ---- Matches ----

public sealed class RecordMatchRequest
{
    public Guid? TournamentId { get; init; }
    /// <summary>Required when there is no tournament; otherwise the tournament's game.</summary>
    public string? Game { get; init; }
    public string PlayerAHandle { get; init; } = string.Empty;
    public string PlayerBHandle { get; init; } = string.Empty;
    /// <summary>Handle of the winner: must be player A or player B.</summary>
    public string WinnerHandle { get; init; } = string.Empty;
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public string? EvidenceUrl { get; init; }
    public DateTime? PlayedAt { get; init; }
}

public sealed class ReverseMatchRequest
{
    public string Reason { get; init; } = string.Empty;
}

public sealed class MatchSummaryDto
{
    public Guid Id { get; init; }
    public Guid? TournamentId { get; init; }
    public string Game { get; init; } = string.Empty;
    public PlayerRefDto PlayerA { get; init; } = new();
    public PlayerRefDto PlayerB { get; init; } = new();
    public string? WinnerHandle { get; init; }
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public int DeltaA { get; init; }
    public int DeltaB { get; init; }
    public string? EvidenceUrl { get; init; }
    public bool IsReversal { get; init; }
    public Guid? ReversesMatchId { get; init; }
    public bool Reversed { get; init; }
    public string? Note { get; init; }
    public DateTime PlayedAt { get; init; }
}

public interface IMatchService
{
    Task<MatchSummaryDto> RecordAsync(RecordMatchRequest request, AdminActor actor, CancellationToken ct = default);
    Task<MatchSummaryDto> ReverseAsync(Guid matchId, ReverseMatchRequest request, AdminActor actor, CancellationToken ct = default);
    Task<PagedResult<MatchSummaryDto>> ListAsync(Guid? tournamentId, PageQuery page, CancellationToken ct = default);
    Task<MatchSummaryDto[]> ForUserAsync(Guid userId, int take, CancellationToken ct = default);
}
