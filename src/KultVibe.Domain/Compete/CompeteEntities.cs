using KultVibe.Domain.Common;

namespace KultVibe.Domain.Compete;

/// <summary>One player's rating in one game (TDD section 7).</summary>
public class PlayerRating
{
    public Guid UserId { get; set; }
    /// <summary>Game key, lower-case, for example "efootball".</summary>
    public string Game { get; set; } = string.Empty;
    public int Elo { get; set; } = Compete.Elo.StartingRating;
    public int Wins { get; set; }
    public int Losses { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Concurrent results for the same player cannot both win.</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>Every rating change, written in the same transaction as the match. Never edited.</summary>
public class EloHistory
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public string Game { get; set; } = string.Empty;
    public Guid MatchId { get; set; }
    public int Before { get; set; }
    public int After { get; set; }
    public int Delta { get; set; }
    /// <summary>City and region at the time, so weekly city boards do not move when a player moves.</summary>
    public string? City { get; set; }
    public string? Region { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum TournamentFormat
{
    SingleElimination = 1,
    DoubleElimination = 2,
    RoundRobin = 3,
    Swiss = 4,
    League = 5,
    /// <summary>Round-robin groups, then a single-elimination playoff (Prompt 6).</summary>
    GroupStage = 6,
}

/// <summary>
/// Stored as strings. "Open" is the Published stage (registration open) and "InProgress" is Live: the
/// names stay because rows written before Prompt 6 hold them. <see cref="TournamentLifecycle"/> maps
/// them to the stage names the API shows.
/// </summary>
public enum TournamentStatus
{
    Open = 1,
    InProgress = 2,
    Completed = 3,
    Cancelled = 4,
    Draft = 5,
    RegistrationClosed = 6,
    CheckIn = 7,
}

public enum EntryType
{
    Solo = 1,
    /// <summary>Four players from one team; only the captain registers, checks in and submits.</summary>
    Squad = 2,
}

/// <summary>A tournament created by an admin. Registration is free in Phase 2; the prize is text only.</summary>
public class Tournament : BaseEntity
{
    public string Title { get; set; } = string.Empty;
    public string Game { get; set; } = string.Empty;
    public TournamentFormat Format { get; set; }
    public TournamentStatus Status { get; set; } = TournamentStatus.Open;
    public int Capacity { get; set; }
    /// <summary>Kept in step with registrations by an atomic update, so the cap holds under load.</summary>
    public int RegisteredCount { get; set; }
    public DateTime RegistrationDeadline { get; set; }
    public DateTime StartsAt { get; set; }
    public int? MinElo { get; set; }
    public string? PrizeDescription { get; set; }
    public string? SponsorName { get; set; }
    public string? Rules { get; set; }
    public string? Schedule { get; set; }
    public string? City { get; set; }
    public Guid CreatedByUserId { get; set; }

    // Founders Cup support (Prompt 4). All nullable or defaulted: additive.
    /// <summary>Mobile, Console or PC.</summary>
    public string? Platform { get; set; }
    public DateTime? CheckInAt { get; set; }
    /// <summary>Prize lines as typed, one per line ("1st: ₦500,000").</summary>
    public string? PrizeBreakdown { get; set; }
    /// <summary>WhatsApp or Discord group. Only registered players and admins see it.</summary>
    public string? CommunityLink { get; set; }
    public string? SponsorLogoUrl { get; set; }
    public string? SponsorLogoPublicId { get; set; }
    /// <summary>At most one tournament is featured (filtered unique index); the homepage banner shows it.</summary>
    public bool IsFeatured { get; set; }

    // Tournament engine (Prompt 6). All nullable or defaulted: additive.
    /// <summary>The organisation running it. Tournaments created before Prompt 6 belong to KultVibe.</summary>
    public Guid? OrganisationId { get; set; }
    public EntryType EntryType { get; set; } = EntryType.Solo;
    /// <summary>1 for solo, 4 for squads.</summary>
    public int TeamSize { get; set; } = 1;
    /// <summary>Check-in opens this long before the start and closes at the start.</summary>
    public int CheckInWindowMinutes { get; set; } = 30;
    /// <summary>After one side submits, the other has this long to submit or dispute.</summary>
    public int ResponseWindowMinutes { get; set; } = 30;
    /// <summary>After a match is ready, both sides have this long to report ready or submit.</summary>
    public int NoShowWindowMinutes { get; set; } = 15;
    /// <summary>Double elimination: a second grand final when the losers-bracket side wins the first.</summary>
    public bool BracketReset { get; set; } = true;
    /// <summary>Group stage: players per group and how many advance from each group.</summary>
    public int GroupSize { get; set; } = 4;
    public int GroupAdvance { get; set; } = 2;
    /// <summary>Random seed used to break equal-ELO ties, stored so the bracket can be rebuilt identically.</summary>
    public int? BracketSeed { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime? LiveAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    public Guid? ChampionEntryId { get; set; }
    /// <summary>Manual "prize paid" mark (no money moves until Prompt 7).</summary>
    public DateTime? PrizePaidAt { get; set; }
    public Guid? PrizePaidByUserId { get; set; }

    public TournamentStage Stage => TournamentLifecycle.StageOf(Status);

    public bool RegistrationOpen(DateTime now)
        => Status == TournamentStatus.Open && now < RegistrationDeadline && RegisteredCount < Capacity;
}

/// <summary>1st, 2nd and 3rd place, set by an admin ("Mark winner"). Replaced as a set, never edited in place.</summary>
public class TournamentPlacement
{
    public Guid TournamentId { get; set; }
    /// <summary>1, 2 or 3.</summary>
    public int Place { get; set; }
    public Guid UserId { get; set; }
    public DateTime AwardedAt { get; set; }

    public const string FoundersCupTitle = "Founders Cup";
    public static bool IsFoundersCup(string title) => title.Contains(FoundersCupTitle, StringComparison.OrdinalIgnoreCase);
}

public class TournamentRegistration
{
    public Guid TournamentId { get; set; }
    public Guid UserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReminderSentAt { get; set; }
}

/// <summary>
/// A recorded result. Corrections never edit a match: a reversal is a new match row that points
/// at the original (<see cref="ReversesMatchId"/>) and undoes its rating changes.
/// </summary>
public class Match
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TournamentId { get; set; }
    public string Game { get; set; } = string.Empty;
    public Guid PlayerAId { get; set; }
    public Guid PlayerBId { get; set; }
    public Guid WinnerId { get; set; }
    public int? ScoreA { get; set; }
    public int? ScoreB { get; set; }
    public string? EvidenceUrl { get; set; }
    public Guid? RecordedByUserId { get; set; }
    public Guid? ReversesMatchId { get; set; }
    public string? Note { get; set; }
    public DateTime PlayedAt { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public bool IsReversal => ReversesMatchId.HasValue;
}

/// <summary>Raised when a result is recorded. Notifications and achievements subscribe.</summary>
/// <param name="FromEngine">Raised by the tournament engine, which sends its own match-card notifications.</param>
public sealed record MatchConfirmed(Guid MatchId, string Game, Guid WinnerId, Guid LoserId, int WinnerDelta, int LoserDelta, Guid? TournamentId, bool IsReversal, bool FromEngine = false);
