using KultVibe.Domain.Common;

namespace KultVibe.Domain.Compete;

// Tournament engine (Prompt 6, CMP-05 to CMP-10). Enums are stored as strings, times are UTC.

public enum EntryStatus
{
    Registered = 1,
    CheckedIn = 2,
    /// <summary>In the bracket and still playing.</summary>
    Active = 3,
    Eliminated = 4,
    Champion = 5,
    /// <summary>Did not check in; removed before the bracket was drawn.</summary>
    Removed = 6,
    Disqualified = 7,
}

/// <summary>One side of a tournament: a solo player or a squad (team captain plus members).</summary>
public class TournamentEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TournamentId { get; set; }
    /// <summary>Solo entries: the player.</summary>
    public Guid? UserId { get; set; }
    /// <summary>Squad entries: the team.</summary>
    public Guid? TeamId { get; set; }
    /// <summary>Registers, checks in, reports ready and submits results. The player for solo entries.</summary>
    public Guid CaptainUserId { get; set; }
    /// <summary>Handle or team name when the entry was made.</summary>
    public string DisplayName { get; set; } = string.Empty;
    public EntryStatus Status { get; set; } = EntryStatus.Registered;
    /// <summary>Per-game ELO used for seeding (team average for squads), captured when the bracket is drawn.</summary>
    public int SeedElo { get; set; }
    /// <summary>1 is the top seed. Null until the bracket is drawn.</summary>
    public int? Seed { get; set; }
    public DateTime? CheckedInAt { get; set; }
    /// <summary>Set when an organiser forced the check-in.</summary>
    public Guid? CheckedInByUserId { get; set; }
    public int? FinalPlace { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public bool IsCheckedIn => CheckedInAt is not null;
}

/// <summary>The players of a squad entry, fixed at registration.</summary>
public class TournamentEntryMember
{
    public Guid EntryId { get; set; }
    public Guid UserId { get; set; }
}

public enum BracketSection
{
    /// <summary>Single elimination, or the winners bracket of double elimination.</summary>
    Winners = 1,
    Losers = 2,
    /// <summary>Round 1 is the grand final; round 2 is the optional reset.</summary>
    GrandFinal = 3,
    RoundRobin = 4,
    Group = 5,
    Playoff = 6,
}

public enum MatchStatus
{
    /// <summary>Waiting for one or both sides.</summary>
    Pending = 1,
    /// <summary>Both sides known; play now.</summary>
    Ready = 2,
    /// <summary>One side has submitted a score.</summary>
    Submitted = 3,
    /// <summary>Scores matched, or the response window passed (then <see cref="TournamentMatch.Uncontested"/>).</summary>
    Confirmed = 4,
    Disputed = 5,
    Ruled = 6,
    /// <summary>Organiser awarded the match after a no-show. Never changes ELO.</summary>
    Walkover = 7,
    /// <summary>Only one side exists; it advances automatically.</summary>
    Bye = 8,
    /// <summary>Neither side exists (or an unused grand-final reset).</summary>
    Void = 9,
    /// <summary>Organiser removed both sides after a no-show.</summary>
    DoubleDisqualified = 10,
}

/// <summary>Whether a side of a match is known yet.</summary>
public enum SlotState
{
    Waiting = 0,
    Filled = 1,
    /// <summary>Nobody will ever fill it (a bye, or the source match produced no one).</summary>
    Empty = 2,
}

/// <summary>One match in a bracket. Results that change ELO also write a <see cref="Match"/> row.</summary>
public class TournamentMatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TournamentId { get; set; }
    public BracketSection Section { get; set; }
    public int Round { get; set; }
    /// <summary>1-based position within the round (and group).</summary>
    public int Position { get; set; }
    /// <summary>Group stage: 1-based group number.</summary>
    public int? GroupNumber { get; set; }

    public Guid? EntryAId { get; set; }
    public Guid? EntryBId { get; set; }
    public SlotState SlotA { get; set; }
    public SlotState SlotB { get; set; }

    public MatchStatus Status { get; set; } = MatchStatus.Pending;
    public Guid? WinnerEntryId { get; set; }
    public Guid? LoserEntryId { get; set; }
    public int? ScoreA { get; set; }
    public int? ScoreB { get; set; }
    /// <summary>Confirmed because the other side did not respond in time. Never changes ELO.</summary>
    public bool Uncontested { get; set; }

    /// <summary>Where the winner goes: match and slot (1 = A, 2 = B).</summary>
    public Guid? NextMatchId { get; set; }
    public int? NextSlot { get; set; }
    /// <summary>Double elimination: where the loser drops.</summary>
    public Guid? LoserNextMatchId { get; set; }
    public int? LoserNextSlot { get; set; }

    public DateTime? ReadyAt { get; set; }
    /// <summary>Side A / B pressed "I'm here".</summary>
    public DateTime? ReadyAAt { get; set; }
    public DateTime? ReadyBAt { get; set; }
    public DateTime? SubmittedAt { get; set; }
    /// <summary>When the first submission stands uncontested.</summary>
    public DateTime? ResponseDeadline { get; set; }
    public DateTime? NoShowAlertedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>ELO, history and bracket moves are done; replaying the confirmation changes nothing.</summary>
    public DateTime? ResultAppliedAt { get; set; }
    public int ReplayCount { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public bool IsFinished => Status is MatchStatus.Confirmed or MatchStatus.Ruled or MatchStatus.Walkover or MatchStatus.Bye
        or MatchStatus.Void or MatchStatus.DoubleDisqualified;

    /// <summary>Played and open for submissions or a dispute.</summary>
    public bool IsPlayable => Status is MatchStatus.Ready or MatchStatus.Submitted;

    public Guid? EntryFor(int slot) => slot == 1 ? EntryAId : EntryBId;
    public int? SlotOf(Guid entryId) => EntryAId == entryId ? 1 : EntryBId == entryId ? 2 : null;
}

/// <summary>A side's reported score. Superseded when a referee orders a replay.</summary>
public class MatchSubmission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MatchId { get; set; }
    public Guid EntryId { get; set; }
    public Guid SubmittedByUserId { get; set; }
    /// <summary>Scores as A and B of the match (converted from the submitter's "us / them").</summary>
    public int ScoreA { get; set; }
    public int ScoreB { get; set; }
    public string? ClipUrl { get; set; }
    /// <summary>Anti-cheat: where it came from. Flags inform the referee; they never decide a match.</summary>
    public string? Ip { get; set; }
    public string? DeviceFingerprint { get; set; }
    public bool Superseded { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A screenshot stored in Cloudinary's authenticated delivery type (never public).</summary>
public class MatchEvidence
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SubmissionId { get; set; }
    public Guid MatchId { get; set; }
    public string PublicId { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public long Version { get; set; }
    /// <summary>64-bit perceptual hash (hex) from Cloudinary, for duplicate detection.</summary>
    public string? PerceptualHash { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum MatchFlagKind
{
    /// <summary>The same (or near-identical) screenshot was used in another match.</summary>
    DuplicateEvidence = 1,
    /// <summary>Both sides submitted from the same IP address.</summary>
    SameIp = 2,
    /// <summary>Both sides submitted from the same device fingerprint.</summary>
    SameDevice = 3,
}

public class MatchFlag
{
    public long Id { get; set; }
    public Guid MatchId { get; set; }
    public MatchFlagKind Kind { get; set; }
    public string Detail { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum DisputeStatus
{
    Open = 1,
    /// <summary>A referee has taken the case.</summary>
    Claimed = 2,
    Ruled = 3,
    /// <summary>Closed without a ruling (the tournament was cancelled).</summary>
    Closed = 4,
}

public enum DisputeRuling
{
    /// <summary>The referee sets the winner and score.</summary>
    Result = 1,
    /// <summary>The match is played again; submissions are cleared.</summary>
    Replay = 2,
}

public class Dispute
{
    /// <summary>CMP-09: a referee rules within 2 hours.</summary>
    public static readonly TimeSpan Sla = TimeSpan.FromHours(2);
    /// <summary>SlaWarning goes out when less than this remains.</summary>
    public static readonly TimeSpan WarningBefore = TimeSpan.FromMinutes(30);

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MatchId { get; set; }
    public Guid TournamentId { get; set; }
    public Guid? OrganisationId { get; set; }
    /// <summary>Null when the dispute opened automatically because scores did not match.</summary>
    public Guid? OpenedByUserId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DisputeStatus Status { get; set; } = DisputeStatus.Open;
    public DateTime OpenedAt { get; set; } = DateTime.UtcNow;
    public DateTime SlaDeadline { get; set; }
    public Guid? ClaimedByUserId { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DisputeRuling? Ruling { get; set; }
    public Guid? WinnerEntryId { get; set; }
    public int? ScoreA { get; set; }
    public int? ScoreB { get; set; }
    /// <summary>Optional rulebook reference ("Rule 4.2, disconnects").</summary>
    public string? RuleApplied { get; set; }
    /// <summary>Mandatory; shown to both sides.</summary>
    public string? RulingReason { get; set; }
    public Guid? RuledByUserId { get; set; }
    public DateTime? RuledAt { get; set; }
    public DateTime? SlaWarningSentAt { get; set; }
    /// <summary>Set when the deadline passed without a ruling and admins were alerted.</summary>
    public DateTime? EscalatedAt { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public bool IsOpen => Status is DisputeStatus.Open or DisputeStatus.Claimed;
    public bool MissedSla(DateTime now) => (RuledAt ?? now) > SlaDeadline;
}

public enum OrganisationStatus
{
    Pending = 1,
    Approved = 2,
    Rejected = 3,
    Archived = 4,
}

/// <summary>Runs tournaments. A user applies; a platform admin approves (Prompt 6, B1).</summary>
public class Organisation : BaseEntity
{
    /// <summary>The platform's own organisation (Founders Cup and tournaments created before Prompt 6).</summary>
    public static readonly Guid PlatformId = new("4b560000-0000-4000-8000-000000000001");
    public const string PlatformSlug = "kultvibe";

    public string Name { get; set; } = string.Empty;
    public string NameNormalized { get; set; } = string.Empty;
    /// <summary>URL handle, lower case, unique: /org/{slug}.</summary>
    public string Slug { get; set; } = string.Empty;
    public string? Bio { get; set; }
    public string? ContactEmail { get; set; }
    public string? City { get; set; }
    public string? Website { get; set; }
    public string? XHandle { get; set; }
    public string? Instagram { get; set; }
    public string? Discord { get; set; }
    public string? LogoUrl { get; set; }
    public string? LogoPublicId { get; set; }
    public OrganisationStatus Status { get; set; } = OrganisationStatus.Pending;
    /// <summary>Null for the platform organisation.</summary>
    public Guid? OwnerUserId { get; set; }
    public bool IsPlatform { get; set; }
    /// <summary>Asked to run paid tournaments (needs CAC documents, Prompt 7). Stored only.</summary>
    public bool VerificationRequested { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public string? ReviewNote { get; set; }
}

public enum OrgMemberRole
{
    /// <summary>Everything, including the roster.</summary>
    Owner = 1,
    /// <summary>Creates and runs tournaments.</summary>
    TournamentAdmin = 2,
    /// <summary>Listed on the roster; no management rights (streams arrive later).</summary>
    Caster = 3,
}

public class OrganisationMember
{
    public Guid OrganisationId { get; set; }
    public Guid UserId { get; set; }
    public OrgMemberRole Role { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    public bool CanManageTournaments => Role is OrgMemberRole.Owner or OrgMemberRole.TournamentAdmin;
}

/// <summary>
/// Where a referee may rule: one row with a null organisation means every tournament; otherwise one
/// row per organisation. A referee never rules on a match they or a teammate play in.
/// </summary>
public class RefereeScope
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public Guid? OrganisationId { get; set; }
    public DateTime GrantedAt { get; set; } = DateTime.UtcNow;
    public Guid? GrantedByUserId { get; set; }
}

// Domain events raised by the tournament engine. Notifications and SignalR subscribe to them.
public sealed record TournamentStageChanged(Guid TournamentId, TournamentStage From, TournamentStage To);
public sealed record BracketUpdated(Guid TournamentId);
public sealed record TournamentMatchReady(Guid TournamentId, Guid MatchId);
public sealed record MatchResultSubmitted(Guid TournamentId, Guid MatchId, Guid EntryId);
public sealed record MatchAutoConfirmed(Guid TournamentId, Guid MatchId, bool Uncontested);
public sealed record DisputeOpened(Guid DisputeId, Guid TournamentId, Guid MatchId, bool Automatic);
public sealed record DisputeResolved(Guid DisputeId, Guid TournamentId, Guid MatchId, DisputeRuling Ruling);
public sealed record WalkoverAwarded(Guid TournamentId, Guid MatchId, Guid? WinnerEntryId);
public sealed record EntryEliminated(Guid TournamentId, Guid EntryId, Guid MatchId);
public sealed record TournamentChampion(Guid TournamentId, Guid EntryId);
public sealed record NoShowDetected(Guid TournamentId, Guid MatchId);
public sealed record DisputeSlaWarning(Guid DisputeId, Guid TournamentId, Guid MatchId);
public sealed record DisputeSlaMissed(Guid DisputeId, Guid TournamentId, Guid MatchId);
public sealed record CheckInOpened(Guid TournamentId);
