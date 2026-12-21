using KultVibe.Application.Common;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Application.Compete;

// Tournament engine contracts (Prompt 6): brackets, match rooms, disputes, organisations, referees.

/// <summary>One side of a match: a player (solo) or a team (squad).</summary>
public sealed class EntryRefDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? AvatarUrl { get; init; }
    public Guid? TeamId { get; init; }
    public int? Seed { get; init; }
    public int SeedElo { get; init; }
    /// <summary>Registered, CheckedIn, Active, Eliminated, Champion, Removed or Disqualified.</summary>
    public string Status { get; init; } = string.Empty;
    public bool CheckedIn { get; init; }
    /// <summary>Squads: the players (captain first).</summary>
    public PlayerRefDto[] Members { get; init; } = Array.Empty<PlayerRefDto>();
}

public sealed class BracketMatchDto
{
    public Guid Id { get; init; }
    /// <summary>Winners, Losers, GrandFinal, RoundRobin, Group or Playoff.</summary>
    public string Section { get; init; } = string.Empty;
    public int Round { get; init; }
    public int Position { get; init; }
    public int? Group { get; init; }
    /// <summary>"Round of 16", "Quarter-final", "Losers round 2", "Grand final".</summary>
    public string RoundLabel { get; init; } = string.Empty;
    public EntryRefDto? A { get; init; }
    public EntryRefDto? B { get; init; }
    /// <summary>Waiting, Filled or Empty (a bye).</summary>
    public string SlotA { get; init; } = string.Empty;
    public string SlotB { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public Guid? WinnerEntryId { get; init; }
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public bool Uncontested { get; init; }
    public Guid? NextMatchId { get; init; }
    public DateTime? ReadyAt { get; init; }
    public DateTime? CompletedAt { get; init; }
}

public sealed class StandingDto
{
    public int? Group { get; init; }
    public int Position { get; init; }
    public EntryRefDto Entry { get; init; } = new();
    public int Played { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public int ScoreFor { get; init; }
    public int ScoreAgainst { get; init; }
}

public sealed class BracketDto
{
    public Guid TournamentId { get; init; }
    public string Format { get; init; } = string.Empty;
    public string Stage { get; init; } = string.Empty;
    public string EntryType { get; init; } = "Solo";
    /// <summary>False until the tournament goes live and the bracket is drawn.</summary>
    public bool Drawn { get; init; }
    public BracketMatchDto[] Matches { get; init; } = Array.Empty<BracketMatchDto>();
    public StandingDto[] Standings { get; init; } = Array.Empty<StandingDto>();
    public EntryRefDto? Champion { get; init; }
    /// <summary>The signed-in viewer's entry, so their path can be highlighted.</summary>
    public Guid? MyEntryId { get; init; }
}

public sealed class SubmissionDto
{
    public Guid Id { get; init; }
    public Guid EntryId { get; init; }
    public string? SubmittedBy { get; init; }
    public int ScoreA { get; init; }
    public int ScoreB { get; init; }
    public string? ClipUrl { get; init; }
    public int EvidenceCount { get; init; }
    public DateTime CreatedAt { get; init; }
    public bool Mine { get; init; }
}

public sealed class EvidenceDto
{
    public Guid Id { get; init; }
    public Guid SubmissionId { get; init; }
    public Guid EntryId { get; init; }
    /// <summary>Short-lived signed link (minutes). Ask again for a fresh one.</summary>
    public string Url { get; init; } = string.Empty;
    public DateTime ExpiresAt { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class MatchFlagDto
{
    /// <summary>DuplicateEvidence, SameIp or SameDevice. Flags inform the referee; they never decide a match.</summary>
    public string Kind { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
}

public sealed class DisputeSummaryDto
{
    public Guid Id { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public bool Automatic { get; init; }
    public DateTime OpenedAt { get; init; }
    public DateTime SlaDeadline { get; init; }
    public string? Ruling { get; init; }
    public string? RulingReason { get; init; }
    public string? RuleApplied { get; init; }
    public DateTime? RuledAt { get; init; }
    public PlayerRefDto? Referee { get; init; }
}

/// <summary>C3 Match room.</summary>
public sealed class MatchRoomDto
{
    public Guid Id { get; init; }
    public Guid TournamentId { get; init; }
    public string TournamentTitle { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string Section { get; init; } = string.Empty;
    public string RoundLabel { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public EntryRefDto? A { get; init; }
    public EntryRefDto? B { get; init; }
    /// <summary>1 or 2 when the viewer plays in this match.</summary>
    public int? MySlot { get; init; }
    /// <summary>Solo player, or the squad captain: only they submit, report ready and dispute.</summary>
    public bool IsCaptain { get; init; }
    public bool CanReady { get; init; }
    public bool CanSubmit { get; init; }
    public bool CanDispute { get; init; }
    public DateTime? ReadyAt { get; init; }
    public DateTime? ReadyAAt { get; init; }
    public DateTime? ReadyBAt { get; init; }
    public DateTime? NoShowDeadline { get; init; }
    public DateTime? ResponseDeadline { get; init; }
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public Guid? WinnerEntryId { get; init; }
    public bool Uncontested { get; init; }
    public SubmissionDto[] Submissions { get; init; } = Array.Empty<SubmissionDto>();
    public DisputeSummaryDto? Dispute { get; init; }
    /// <summary>Players, the assigned referee and admins can open the evidence.</summary>
    public bool CanViewEvidence { get; init; }
    /// <summary>Referee and admin only.</summary>
    public MatchFlagDto[] Flags { get; init; } = Array.Empty<MatchFlagDto>();
    public int ResponseWindowMinutes { get; init; }
}

/// <summary>A live or upcoming bracket match for the signed-in player (dashboard "My next match").</summary>
public sealed class MyMatchDto
{
    public Guid MatchId { get; init; }
    public Guid TournamentId { get; init; }
    public string TournamentTitle { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string RoundLabel { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public EntryRefDto? Opponent { get; init; }
    public DateTime? ReadyAt { get; init; }
    public DateTime? ResponseDeadline { get; init; }
    public DateTime? NoShowDeadline { get; init; }
    /// <summary>True when the viewer's side must act now (report, respond or play).</summary>
    public bool ActionNeeded { get; init; }
}

public sealed class SubmitResultRequest
{
    /// <summary>Your side's score.</summary>
    public int ScoreFor { get; init; }
    public int ScoreAgainst { get; init; }
    /// <summary>At least one screenshot uploaded with the evidence signature.</summary>
    public string[] EvidencePublicIds { get; init; } = Array.Empty<string>();
    /// <summary>Optional clip link (YouTube, Twitch, TikTok and the other allowed hosts).</summary>
    public string? ClipUrl { get; init; }
}

public sealed class OpenDisputeRequest
{
    public string Reason { get; init; } = string.Empty;
}

/// <summary>Signed upload into Cloudinary's authenticated delivery type. Send type and phash with the form.</summary>
public sealed class EvidenceUploadSignatureDto
{
    public string UploadUrl { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public long Timestamp { get; init; }
    public string Signature { get; init; } = string.Empty;
    public string Folder { get; init; } = string.Empty;
    public string PublicId { get; init; } = string.Empty;
    public string AllowedFormats { get; init; } = string.Empty;
    public long MaxBytes { get; init; }
    public string? Transformation { get; init; }
    /// <summary>Always "authenticated": never publicly reachable.</summary>
    public string Type { get; init; } = "authenticated";
    public string Phash { get; init; } = "true";
}

/// <summary>What the evidence store knows about an uploaded file, checked server-side.</summary>
public sealed record StoredEvidence(string PublicId, string Format, long Bytes, long Version, string? PerceptualHash);

/// <summary>Evidence files: signed uploads, server checks and short-lived signed links (Cloudinary in production).</summary>
public interface IEvidenceStore
{
    bool IsConfigured { get; }
    string FolderFor(Guid matchId, Guid userId);
    EvidenceUploadSignatureDto CreateSignature(Guid matchId, Guid userId);
    /// <summary>Checks type, size and magic bytes; deletes and throws a validation error when it fails.</summary>
    Task<StoredEvidence> VerifyAsync(string publicId, CancellationToken ct = default);
    (string Url, DateTime ExpiresAt) SignedUrl(string publicId, string format);
}

/// <summary>Prompt 7 hook (CMP-10/CMP-17): pays prizes from escrow. A no-op until the wallet ships.</summary>
public interface IPayoutService
{
    Task TournamentCompletedAsync(Guid tournamentId, CancellationToken ct = default);
}

/// <summary>Lifecycle, check-in, bracket and results for engine tournaments.</summary>
public interface ITournamentEngine
{
    Task<BracketDto> BracketAsync(Guid tournamentId, Guid? viewerId, CancellationToken ct = default);
    Task PublishAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
    Task CloseRegistrationAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
    Task OpenCheckInAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
    /// <summary>Removes entries that did not check in, seeds by ELO, draws the bracket and opens round 1.</summary>
    Task GoLiveAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
    Task CancelAsync(Guid tournamentId, string reason, AdminActor actor, CancellationToken ct = default);
    Task MarkPrizePaidAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default);
    Task CheckInAsync(Guid tournamentId, Guid userId, CancellationToken ct = default);
    Task ForceCheckInAsync(Guid tournamentId, Guid entryId, AdminActor actor, CancellationToken ct = default);
    /// <summary>
    /// Applies a decided result in one transaction: bracket moves, ELO and history (not for walkovers),
    /// achievements, audit, then events. Replaying it changes nothing.
    /// </summary>
    Task ApplyResultAsync(Guid matchId, Guid? winnerEntryId, KultVibe.Domain.Compete.MatchStatus status, int? scoreA, int? scoreB, bool uncontested, AdminActor actor, CancellationToken ct = default);
    Task<MyMatchDto[]> MyMatchesAsync(Guid userId, CancellationToken ct = default);
}

public interface IMatchFlowService
{
    Task<MatchRoomDto> RoomAsync(Guid matchId, Guid viewerId, CancellationToken ct = default);
    Task<MatchRoomDto> ReportReadyAsync(Guid matchId, Guid userId, CancellationToken ct = default);
    Task<EvidenceUploadSignatureDto> EvidenceSignatureAsync(Guid matchId, Guid userId, CancellationToken ct = default);
    Task<MatchRoomDto> SubmitAsync(Guid matchId, Guid userId, SubmitResultRequest request, string? ip, string? device, CancellationToken ct = default);
    Task<MatchRoomDto> OpenDisputeAsync(Guid matchId, Guid userId, OpenDisputeRequest request, CancellationToken ct = default);
    Task<EvidenceDto[]> EvidenceAsync(Guid matchId, Guid viewerId, CancellationToken ct = default);
    Task AwardWalkoverAsync(Guid tournamentId, Guid matchId, Guid winnerEntryId, AdminActor actor, CancellationToken ct = default);
    Task DoubleDisqualifyAsync(Guid tournamentId, Guid matchId, AdminActor actor, CancellationToken ct = default);
}

// ---- Disputes and referees ----

public sealed class DisputeRowDto
{
    public Guid Id { get; init; }
    public Guid MatchId { get; init; }
    public Guid TournamentId { get; init; }
    public string TournamentTitle { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string? OrganisationName { get; init; }
    public string? OrganisationSlug { get; init; }
    /// <summary>"shadow_ng vs abuja_ace".</summary>
    public string MatchLabel { get; init; } = string.Empty;
    public string RoundLabel { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public bool Automatic { get; init; }
    /// <summary>Open, Claimed, Ruled or Closed.</summary>
    public string Status { get; init; } = string.Empty;
    public DateTime OpenedAt { get; init; }
    public DateTime SlaDeadline { get; init; }
    public bool Overdue { get; init; }
    public bool Escalated { get; init; }
    public bool MissedSla { get; init; }
    public PlayerRefDto? Referee { get; init; }
    public string? Ruling { get; init; }
    public DateTime? RuledAt { get; init; }
    public int? MinutesToRule { get; init; }
    public int FlagCount { get; init; }
}

public sealed class DisputeDetailDto
{
    public DisputeRowDto Dispute { get; init; } = new();
    public EntryRefDto? A { get; init; }
    public EntryRefDto? B { get; init; }
    public SubmissionDto[] Submissions { get; init; } = Array.Empty<SubmissionDto>();
    public EvidenceDto[] Evidence { get; init; } = Array.Empty<EvidenceDto>();
    public MatchFlagDto[] Flags { get; init; } = Array.Empty<MatchFlagDto>();
    public Guid? WinnerEntryId { get; init; }
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public string? RuleApplied { get; init; }
    public string? RulingReason { get; init; }
    public bool CanRule { get; init; }
}

public sealed class RuleDisputeRequest
{
    /// <summary>Result or Replay.</summary>
    public string Ruling { get; init; } = string.Empty;
    public Guid? WinnerEntryId { get; init; }
    public int? ScoreA { get; init; }
    public int? ScoreB { get; init; }
    public string? RuleApplied { get; init; }
    /// <summary>Mandatory; shown to both sides.</summary>
    public string Reason { get; init; } = string.Empty;
}

public sealed class AssignDisputeRequest
{
    public string RefereeHandle { get; init; } = string.Empty;
}

public sealed class RefereeQueueDto
{
    public DisputeRowDto[] Items { get; init; } = Array.Empty<DisputeRowDto>();
    public int Open { get; init; }
    public int Overdue { get; init; }
    public int RuledToday { get; init; }
    public int? AverageMinutesToday { get; init; }
}

public interface IDisputeService
{
    /// <summary>Unclaimed disputes this referee may take, most urgent first.</summary>
    Task<RefereeQueueDto> QueueAsync(Guid refereeId, string? game, CancellationToken ct = default);
    Task<DisputeRowDto[]> MyCasesAsync(Guid refereeId, CancellationToken ct = default);
    Task<PagedResult<DisputeRowDto>> HistoryAsync(Guid refereeId, PageQuery page, CancellationToken ct = default);
    Task<DisputeDetailDto> DetailAsync(Guid disputeId, Guid viewerId, CancellationToken ct = default);
    Task<DisputeDetailDto> ClaimAsync(Guid disputeId, Guid refereeId, CancellationToken ct = default);
    Task<DisputeDetailDto> RuleAsync(Guid disputeId, Guid refereeId, RuleDisputeRequest request, string? ip, CancellationToken ct = default);
    Task<PagedResult<DisputeRowDto>> AdminListAsync(string? status, PageQuery page, CancellationToken ct = default);
    Task<DisputeRowDto> AssignAsync(Guid disputeId, AssignDisputeRequest request, AdminActor actor, CancellationToken ct = default);
}

public sealed class OrgRefDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
}

public sealed class RefereeDto
{
    public Guid UserId { get; init; }
    public PlayerRefDto Player { get; init; } = new();
    public bool AllOrganisations { get; init; }
    public OrgRefDto[] Organisations { get; init; } = Array.Empty<OrgRefDto>();
    public int Rulings { get; init; }
    public bool MfaEnrolled { get; init; }
}

public sealed class SetRefereeRequest
{
    public string Handle { get; init; } = string.Empty;
    public bool AllOrganisations { get; init; } = true;
    public Guid[] OrganisationIds { get; init; } = Array.Empty<Guid>();
}

public interface IRefereeAdminService
{
    Task<RefereeDto[]> ListAsync(CancellationToken ct = default);
    /// <summary>Grants the Referee role (if needed) and sets where they may rule.</summary>
    Task<RefereeDto> SetAsync(SetRefereeRequest request, AdminActor actor, CancellationToken ct = default);
    Task RevokeAsync(Guid userId, AdminActor actor, CancellationToken ct = default);
}

// ---- Organisations ----

public sealed class OrganisationDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string? Bio { get; init; }
    public string? ContactEmail { get; init; }
    public string? City { get; init; }
    public string? Website { get; init; }
    public string? XHandle { get; init; }
    public string? Instagram { get; init; }
    public string? Discord { get; init; }
    public string? LogoUrl { get; init; }
    /// <summary>Pending, Approved, Rejected or Archived.</summary>
    public string Status { get; init; } = string.Empty;
    public bool IsPlatform { get; init; }
    public bool VerificationRequested { get; init; }
    public string? ReviewNote { get; init; }
    /// <summary>The viewer's role (Owner, TournamentAdmin, Caster), "PlatformAdmin", or null.</summary>
    public string? MyRole { get; init; }
    public bool CanManage { get; init; }
    public PlayerRefDto? Owner { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed class SaveOrganisationRequest
{
    public string Name { get; init; } = string.Empty;
    /// <summary>URL handle: 3 to 30 lower-case letters, digits and hyphens. Ignored on update.</summary>
    public string? Slug { get; init; }
    public string? ContactEmail { get; init; }
    public string? City { get; init; }
    public string? Bio { get; init; }
    public string? Website { get; init; }
    public string? XHandle { get; init; }
    public string? Instagram { get; init; }
    public string? Discord { get; init; }
    public bool VerificationRequested { get; init; }
}

public sealed class ReviewOrganisationRequest
{
    public string? Note { get; init; }
}

public sealed class OrgMemberDto
{
    public Guid UserId { get; init; }
    public PlayerRefDto Player { get; init; } = new();
    /// <summary>Owner, TournamentAdmin, Caster, or Referee (granted by KultVibe, read-only here).</summary>
    public string Role { get; init; } = string.Empty;
    public DateTime AddedAt { get; init; }
}

public sealed class OrgMemberRequest
{
    public string Handle { get; init; } = string.Empty;
    /// <summary>TournamentAdmin or Caster.</summary>
    public string Role { get; init; } = string.Empty;
}

public sealed class OrgTournamentRowDto
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    public string Format { get; init; } = string.Empty;
    public string Stage { get; init; } = string.Empty;
    public string EntryType { get; init; } = string.Empty;
    public int Capacity { get; init; }
    public int RegisteredCount { get; init; }
    public int CheckedIn { get; init; }
    public DateTime StartsAt { get; init; }
    public int MatchesPlayed { get; init; }
    public int MatchesTotal { get; init; }
    public int LiveMatches { get; init; }
    public string? PrizeDescription { get; init; }
    public bool IsFeatured { get; init; }
    public bool PrizePaid { get; init; }
}

public sealed class AttentionItemDto
{
    /// <summary>Dispute, NoShow or MissedSla.</summary>
    public string Kind { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public string Link { get; init; } = string.Empty;
    public DateTime At { get; init; }
}

public sealed class OrgHomeDto
{
    public OrganisationDto Organisation { get; init; } = new();
    public int RunningNow { get; init; }
    public int LiveMatches { get; init; }
    public int PlayersThisMonth { get; init; }
    public int NeedsAction { get; init; }
    public int OpenDisputes { get; init; }
    public int NoShows { get; init; }
    public OrgTournamentRowDto[] Tournaments { get; init; } = Array.Empty<OrgTournamentRowDto>();
    public AttentionItemDto[] Attention { get; init; } = Array.Empty<AttentionItemDto>();
}

/// <summary>G4 wizard: everything an organiser sets. Money (paid entry) arrives in Prompt 7.</summary>
public sealed class SaveOrgTournamentRequest
{
    public string Title { get; init; } = string.Empty;
    public string Game { get; init; } = string.Empty;
    /// <summary>SingleElimination, DoubleElimination, RoundRobin or GroupStage.</summary>
    public string Format { get; init; } = "SingleElimination";
    /// <summary>Solo or Squad.</summary>
    public string EntryType { get; init; } = "Solo";
    public int Capacity { get; init; }
    public DateTime RegistrationDeadline { get; init; }
    public DateTime StartsAt { get; init; }
    public int CheckInWindowMinutes { get; init; } = 30;
    public int ResponseWindowMinutes { get; init; } = 30;
    public int NoShowWindowMinutes { get; init; } = 15;
    public bool BracketReset { get; init; } = true;
    public int GroupSize { get; init; } = 4;
    public int GroupAdvance { get; init; } = 2;
    public int? MinElo { get; init; }
    public string? Platform { get; init; }
    public string? City { get; init; }
    public string? Rules { get; init; }
    public string? Schedule { get; init; }
    /// <summary>Prize as text ("Trophy and ₦500,000"). Paid out by hand and marked paid.</summary>
    public string? PrizeDescription { get; init; }
    public string[]? PrizeBreakdown { get; init; }
    public string? CommunityLink { get; init; }
    public bool IsFeatured { get; init; }
}

public sealed class ManageEntryDto
{
    public EntryRefDto Entry { get; init; } = new();
    public DateTime RegisteredAt { get; init; }
    public DateTime? CheckedInAt { get; init; }
    public bool ForcedCheckIn { get; init; }
}

public sealed class NoShowDto
{
    public Guid MatchId { get; init; }
    public string RoundLabel { get; init; } = string.Empty;
    public EntryRefDto? A { get; init; }
    public EntryRefDto? B { get; init; }
    public DateTime ReadyAt { get; init; }
    public DateTime Deadline { get; init; }
    public bool AReady { get; init; }
    public bool BReady { get; init; }
    public bool Overdue { get; init; }
}

/// <summary>G5 run-day console.</summary>
public sealed class ManageTournamentDto
{
    public TournamentDetailDto Tournament { get; init; } = new();
    public string Stage { get; init; } = string.Empty;
    /// <summary>Publish, CloseRegistration, OpenCheckIn, GoLive, Cancel, MarkPrizePaid.</summary>
    public string[] Actions { get; init; } = Array.Empty<string>();
    public ManageEntryDto[] Entries { get; init; } = Array.Empty<ManageEntryDto>();
    public NoShowDto[] NoShows { get; init; } = Array.Empty<NoShowDto>();
    public BracketDto Bracket { get; init; } = new();
    public DisputeRowDto[] Disputes { get; init; } = Array.Empty<DisputeRowDto>();
    public int CheckedIn { get; init; }
    public DateTime? CheckInOpensAt { get; init; }
    public DateTime? PrizePaidAt { get; init; }
    public string? CancelReason { get; init; }
    public bool FormatEnabled { get; init; } = true;
}

public sealed class CancelTournamentRequest
{
    public string Reason { get; init; } = string.Empty;
}

public sealed class WalkoverRequest
{
    public Guid WinnerEntryId { get; init; }
}

public sealed class MonthCountDto
{
    public string Month { get; init; } = string.Empty;
    public int Count { get; init; }
}

public sealed class GameShareDto
{
    public string Game { get; init; } = string.Empty;
    public int Entries { get; init; }
    public int Percent { get; init; }
}

/// <summary>G7: basic counts only (no money).</summary>
public sealed class OrgAnalyticsDto
{
    public int Tournaments { get; init; }
    public int Completed { get; init; }
    public int Entries { get; init; }
    public int UniquePlayers { get; init; }
    /// <summary>Share of players who entered more than one of this organisation's tournaments (0-100).</summary>
    public int RepeatPlayerPercent { get; init; }
    public int Disputes { get; init; }
    public int? AverageMinutesToRule { get; init; }
    public MonthCountDto[] EntriesPerMonth { get; init; } = Array.Empty<MonthCountDto>();
    public GameShareDto[] TopGames { get; init; } = Array.Empty<GameShareDto>();
}

public interface IOrganisationService
{
    Task<OrganisationDto> ApplyAsync(Guid userId, SaveOrganisationRequest request, CancellationToken ct = default);
    Task<OrganisationDto[]> MineAsync(Guid userId, CancellationToken ct = default);
    Task<OrgHomeDto> HomeAsync(string slug, Guid userId, CancellationToken ct = default);
    Task<OrganisationDto> UpdateAsync(string slug, Guid userId, SaveOrganisationRequest request, CancellationToken ct = default);
    Task<OrganisationDto> ArchiveAsync(string slug, Guid userId, CancellationToken ct = default);
    Task<Profiles.AvatarUploadSignatureDto> LogoSignatureAsync(string slug, Guid userId, CancellationToken ct = default);
    Task<OrganisationDto> ConfirmLogoAsync(string slug, Guid userId, string publicId, CancellationToken ct = default);
    Task<OrgMemberDto[]> MembersAsync(string slug, Guid userId, CancellationToken ct = default);
    Task<OrgMemberDto[]> AddMemberAsync(string slug, Guid userId, OrgMemberRequest request, CancellationToken ct = default);
    Task<OrgMemberDto[]> RemoveMemberAsync(string slug, Guid userId, Guid memberId, CancellationToken ct = default);
    Task<OrgTournamentRowDto[]> TournamentsAsync(string slug, Guid userId, CancellationToken ct = default);
    Task<ManageTournamentDto> CreateTournamentAsync(string slug, Guid userId, SaveOrgTournamentRequest request, string? ip, CancellationToken ct = default);
    Task<ManageTournamentDto> UpdateTournamentAsync(string slug, Guid tournamentId, Guid userId, SaveOrgTournamentRequest request, string? ip, CancellationToken ct = default);
    Task<ManageTournamentDto> ManageAsync(string slug, Guid tournamentId, Guid userId, CancellationToken ct = default);
    /// <summary>Checks the caller may run this tournament for this organisation; returns the actor for the audit log.</summary>
    Task<AdminActor> AuthorizeTournamentAsync(string slug, Guid tournamentId, Guid userId, string? ip, CancellationToken ct = default);
    Task<PagedResult<DisputeRowDto>> DisputesAsync(string slug, Guid userId, PageQuery page, CancellationToken ct = default);
    Task<OrgAnalyticsDto> AnalyticsAsync(string slug, Guid userId, CancellationToken ct = default);
    // Platform admin
    Task<PagedResult<OrganisationDto>> AdminListAsync(string? status, PageQuery page, CancellationToken ct = default);
    Task<OrganisationDto> ApproveAsync(Guid id, AdminActor actor, CancellationToken ct = default);
    Task<OrganisationDto> RejectAsync(Guid id, ReviewOrganisationRequest request, AdminActor actor, CancellationToken ct = default);
}

/// <summary>Squad registration: the captain picks the team (and, if the team is bigger, the four players).</summary>
public sealed class RegisterEntryRequest
{
    public Guid? TeamId { get; init; }
    public Guid[]? MemberIds { get; init; }
    /// <summary>Alternative to MemberIds: the players' handles (the web never sees user ids).</summary>
    public string[]? MemberHandles { get; init; }
}

/// <summary>Per-format switches (Features:Formats:{Name}). Single elimination is always on.</summary>
public interface IFormatFlags
{
    bool IsEnabled(KultVibe.Domain.Compete.TournamentFormat format);
    string[] Enabled();
}
