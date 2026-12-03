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
    /// <summary>open, upcoming (open or in progress), completed, all. Default upcoming.</summary>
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
}

public sealed class MyTournamentDto
{
    public TournamentListItemDto Tournament { get; init; } = new();
    public DateTime RegisteredAt { get; init; }
}

public interface ITournamentService
{
    Task<PagedResult<TournamentListItemDto>> ListAsync(TournamentFilter filter, CancellationToken ct = default);
    Task<TournamentDetailDto> GetAsync(Guid id, Guid? viewerId, CancellationToken ct = default);
    Task<TournamentDetailDto> RegisterAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task WithdrawAsync(Guid id, Guid userId, CancellationToken ct = default);
    Task<MyTournamentDto[]> ForUserAsync(Guid userId, CancellationToken ct = default);
    Task<TournamentDetailDto> CreateAsync(SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default);
    Task<TournamentDetailDto> UpdateAsync(Guid id, SaveTournamentRequest request, AdminActor actor, CancellationToken ct = default);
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
