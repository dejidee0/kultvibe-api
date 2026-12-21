using System.Globalization;
using System.Numerics;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Profiles;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>Perceptual-hash comparison for evidence (Cloudinary returns a 64-bit hash as 16 hex characters).</summary>
public static class PerceptualHash
{
    /// <summary>Hashes at or under this distance count as the same picture.</summary>
    public const int DuplicateDistance = 6;

    public static int? Distance(string? a, string? b)
    {
        if (!ulong.TryParse(a, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var x)) return null;
        if (!ulong.TryParse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var y)) return null;
        return BitOperations.PopCount(x ^ y);
    }
}

/// <summary>A5/A6/A9: the match room. Ready, submit with evidence, auto-confirm, auto-dispute, walkovers.</summary>
public sealed class MatchFlowService : IMatchFlowService
{
    public const int MaxEvidence = 4;
    public const int MaxScore = 999;

    private readonly ApplicationDbContext _db;
    private readonly ITournamentEngine _engine;
    private readonly IEvidenceStore _evidence;
    private readonly EngineEventPublisher _events;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;
    private readonly CompeteAccess _access;

    public MatchFlowService(ApplicationDbContext db, ITournamentEngine engine, IEvidenceStore evidence, EngineEventPublisher events, IAuditTrail audit, TimeProvider time, CompeteAccess access)
    {
        _db = db; _engine = engine; _evidence = evidence; _events = events; _audit = audit; _time = time; _access = access;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private sealed record Viewer(TournamentEntry? Entry, int? Slot, bool IsCaptain, bool IsAdmin, bool IsAssignedReferee, bool CanManage)
    {
        public bool IsPlayer => Slot is not null;
        public bool CanSee => IsPlayer || IsAdmin || IsAssignedReferee || CanManage;
    }

    private async Task<(TournamentMatch Match, Tournament Tournament)> LoadAsync(Guid matchId, CancellationToken ct, bool track = false)
    {
        var q = track ? _db.TournamentMatches : _db.TournamentMatches.AsNoTracking();
        var m = await q.FirstOrDefaultAsync(x => x.Id == matchId, ct) ?? throw new NotFoundException("Match not found");
        var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == m.TournamentId, ct);
        return (m, t);
    }

    private async Task<Viewer> ViewerAsync(TournamentMatch m, Tournament t, Guid userId, CancellationToken ct)
    {
        var ids = new[] { m.EntryAId, m.EntryBId }.Where(e => e is not null).Select(e => e!.Value).ToArray();
        var players = await EngineQueries.PlayersAsync(_db, ids, ct);
        TournamentEntry? entry = null;
        int? slot = null;
        foreach (var (entryId, users) in players)
        {
            if (!users.Contains(userId)) continue;
            entry = await _db.TournamentEntries.AsNoTracking().FirstAsync(e => e.Id == entryId, ct);
            slot = m.SlotOf(entryId);
        }
        var admin = await _access.IsAdminAsync(userId, ct);
        var assigned = await _db.Disputes.AnyAsync(d => d.MatchId == m.Id && d.ClaimedByUserId == userId && (d.Status == DisputeStatus.Claimed || d.Status == DisputeStatus.Ruled), ct);
        var manage = !admin && await _access.CanManageAsync(t, userId, ct);
        return new Viewer(entry, slot, entry is not null && entry.CaptainUserId == userId, admin, assigned, manage || admin);
    }

    private static Viewer RequireCaptain(Viewer v)
    {
        if (!v.IsPlayer) throw new NotFoundException("Match not found");
        if (!v.IsCaptain) throw new ForbiddenException("Only your squad captain can do this");
        return v;
    }

    // ---------------- Room ----------------

    public async Task<MatchRoomDto> RoomAsync(Guid matchId, Guid viewerId, CancellationToken ct = default)
    {
        var (m, t) = await LoadAsync(matchId, ct);
        var v = await ViewerAsync(m, t, viewerId, ct);
        if (!v.CanSee) throw new NotFoundException("Match not found");
        return await BuildRoomAsync(m, t, v, ct);
    }

    private async Task<MatchRoomDto> BuildRoomAsync(TournamentMatch m, Tournament t, Viewer v, CancellationToken ct)
    {
        var all = await _db.TournamentMatches.AsNoTracking().Where(x => x.TournamentId == t.Id)
            .Select(x => new TournamentMatch { Id = x.Id, Section = x.Section, Round = x.Round, GroupNumber = x.GroupNumber, Position = x.Position }).ToListAsync(ct);
        var entries = await _db.TournamentEntries.AsNoTracking().Where(e => e.Id == m.EntryAId || e.Id == m.EntryBId).ToListAsync(ct);
        var refs = await EngineQueries.RefsAsync(_db, entries, ct);
        var subs = await _db.MatchSubmissions.AsNoTracking().Where(s => s.MatchId == m.Id && !s.Superseded).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        var counts = await _db.MatchEvidence.AsNoTracking().Where(e => e.MatchId == m.Id).GroupBy(e => e.SubmissionId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var submitters = await PlayerRefs.LoadAsync(_db, subs.Select(s => s.SubmittedByUserId), ct);
        var dispute = await _db.Disputes.AsNoTracking().Where(d => d.MatchId == m.Id).OrderByDescending(d => d.OpenedAt).FirstOrDefaultAsync(ct);
        var showFlags = v.IsAdmin || v.IsAssignedReferee;
        var flags = showFlags
            ? await _db.MatchFlags.AsNoTracking().Where(f => f.MatchId == m.Id).OrderBy(f => f.CreatedAt).ToListAsync(ct)
            : new List<MatchFlag>();
        var live = t.Stage == TournamentStage.Live;
        var mineSubmitted = v.Entry is not null && subs.Any(s => s.EntryId == v.Entry.Id);
        var theirsSubmitted = v.Entry is not null && subs.Any(s => s.EntryId != v.Entry.Id);
        var mySideReady = v.Slot == 1 ? m.ReadyAAt is not null : v.Slot == 2 && m.ReadyBAt is not null;
        return new MatchRoomDto
        {
            Id = m.Id, TournamentId = t.Id, TournamentTitle = t.Title, Game = t.Game, Format = t.Format.ToString(), Section = m.Section.ToString(),
            RoundLabel = EngineQueries.RoundLabel(m, all), Status = m.Status.ToString(),
            A = m.EntryAId is { } a && refs.TryGetValue(a, out var ra) ? ra : null,
            B = m.EntryBId is { } b && refs.TryGetValue(b, out var rb) ? rb : null,
            MySlot = v.Slot, IsCaptain = v.IsCaptain,
            CanReady = live && v.IsCaptain && m.Status == MatchStatus.Ready && !mySideReady,
            CanSubmit = live && v.IsCaptain && m.IsPlayable && !mineSubmitted,
            CanDispute = live && v.IsCaptain && m.Status == MatchStatus.Submitted && theirsSubmitted,
            ReadyAt = m.ReadyAt, ReadyAAt = m.ReadyAAt, ReadyBAt = m.ReadyBAt,
            NoShowDeadline = m.ReadyAt?.AddMinutes(t.NoShowWindowMinutes), ResponseDeadline = m.ResponseDeadline,
            ScoreA = m.ScoreA, ScoreB = m.ScoreB, WinnerEntryId = m.WinnerEntryId, Uncontested = m.Uncontested,
            Submissions = subs.Select(s => new SubmissionDto
            {
                Id = s.Id, EntryId = s.EntryId, SubmittedBy = submitters.Get(s.SubmittedByUserId).Handle, ScoreA = s.ScoreA, ScoreB = s.ScoreB, ClipUrl = s.ClipUrl,
                EvidenceCount = counts.GetValueOrDefault(s.Id), CreatedAt = s.CreatedAt, Mine = v.Entry is not null && s.EntryId == v.Entry.Id,
            }).ToArray(),
            Dispute = dispute is null ? null : await DisputeSummaryAsync(dispute, ct),
            CanViewEvidence = v.IsPlayer || v.IsAdmin || v.IsAssignedReferee,
            Flags = flags.Select(f => new MatchFlagDto { Kind = f.Kind.ToString(), Detail = f.Detail, CreatedAt = f.CreatedAt }).ToArray(),
            ResponseWindowMinutes = t.ResponseWindowMinutes,
        };
    }

    private async Task<DisputeSummaryDto> DisputeSummaryAsync(Dispute d, CancellationToken ct)
    {
        PlayerRefDto? referee = null;
        if (d.ClaimedByUserId is { } r) referee = (await PlayerRefs.LoadAsync(_db, new[] { r }, ct)).Get(r);
        return new DisputeSummaryDto
        {
            Id = d.Id, Status = d.Status.ToString(), Reason = d.Reason, Automatic = d.OpenedByUserId is null, OpenedAt = d.OpenedAt, SlaDeadline = d.SlaDeadline,
            Ruling = d.Ruling?.ToString(), RulingReason = d.RulingReason, RuleApplied = d.RuleApplied, RuledAt = d.RuledAt, Referee = referee,
        };
    }

    // ---------------- Ready ----------------

    public async Task<MatchRoomDto> ReportReadyAsync(Guid matchId, Guid userId, CancellationToken ct = default)
    {
        var (m, t) = await LoadAsync(matchId, ct, track: true);
        var v = RequireCaptain(await ViewerAsync(m, t, userId, ct));
        if (t.Stage != TournamentStage.Live || m.Status != MatchStatus.Ready) throw new BusinessRuleException("This match is not waiting for players");
        if (v.Slot == 1) m.ReadyAAt ??= Now; else m.ReadyBAt ??= Now;
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("The match changed. Refresh and try again."); }
        await _events.PublishAsync(new BracketUpdated(t.Id), ct);
        return await BuildRoomAsync(m, t, v, ct);
    }

    // ---------------- Submit (A5, A9) ----------------

    public async Task<EvidenceUploadSignatureDto> EvidenceSignatureAsync(Guid matchId, Guid userId, CancellationToken ct = default)
    {
        var (m, t) = await LoadAsync(matchId, ct);
        RequireCaptain(await ViewerAsync(m, t, userId, ct));
        if (t.Stage != TournamentStage.Live || !m.IsPlayable) throw new BusinessRuleException("This match is not taking results");
        if (!_evidence.IsConfigured) throw new BusinessRuleException("Evidence uploads are not available right now");
        return _evidence.CreateSignature(m.Id, userId);
    }

    public async Task<MatchRoomDto> SubmitAsync(Guid matchId, Guid userId, SubmitResultRequest request, string? ip, string? device, CancellationToken ct = default)
    {
        if (request.ScoreFor is < 0 or > MaxScore || request.ScoreAgainst is < 0 or > MaxScore) throw new ValidationException($"Scores must be between 0 and {MaxScore}");
        if (request.ScoreFor == request.ScoreAgainst) throw new ValidationException("A match needs a winner: scores cannot be level");
        var ids = (request.EvidencePublicIds ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToArray();
        if (ids.Length == 0) throw new ValidationException("Add a screenshot of the result");
        if (ids.Length > MaxEvidence) throw new ValidationException($"Add at most {MaxEvidence} screenshots");
        var clip = string.IsNullOrWhiteSpace(request.ClipUrl) ? null : request.ClipUrl.Trim();
        if (clip is not null && !UrlAllowList.IsAllowed(clip, UrlAllowList.EvidenceHosts)) throw new ValidationException("Clip link must be an https link to YouTube, Twitch, TikTok or another supported site");

        var (m0, t) = await LoadAsync(matchId, ct);
        var v = RequireCaptain(await ViewerAsync(m0, t, userId, ct));
        if (t.Stage != TournamentStage.Live || !m0.IsPlayable) throw new BusinessRuleException("This match is not taking results");
        var folder = _evidence.FolderFor(m0.Id, userId) + "/";
        if (ids.Any(id => !id.StartsWith(folder, StringComparison.Ordinal))) throw new ValidationException("Upload the screenshot with the evidence signature for this match");
        if (await _db.MatchEvidence.AnyAsync(e => ids.Contains(e.PublicId), ct)) throw new ValidationException("That screenshot was already used");
        // Type, size and magic bytes are checked against the stored file before anything is written.
        var stored = new List<StoredEvidence>();
        foreach (var id in ids) stored.Add(await _evidence.VerifyAsync(id, ct));

        var post = new List<object>();
        (Guid Winner, int A, int B)? confirm = null;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            post.Clear();
            confirm = null;
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlRawAsync("EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000", new object[] { $"kv-match-{matchId:N}" }, ct);
            var m = await _db.TournamentMatches.FirstAsync(x => x.Id == matchId, ct);
            if (!m.IsPlayable) throw new BusinessRuleException("This match is not taking results");
            var entryId = v.Entry!.Id;
            var existing = await _db.MatchSubmissions.Where(s => s.MatchId == m.Id && !s.Superseded).ToListAsync(ct);
            if (existing.Any(s => s.EntryId == entryId)) throw new ConflictException("You already submitted this result. Open a dispute if something is wrong.");

            var (scoreA, scoreB) = v.Slot == 1 ? (request.ScoreFor, request.ScoreAgainst) : (request.ScoreAgainst, request.ScoreFor);
            var sub = new MatchSubmission
            {
                MatchId = m.Id, EntryId = entryId, SubmittedByUserId = userId, ScoreA = scoreA, ScoreB = scoreB, ClipUrl = clip,
                Ip = Trim(ip, 64), DeviceFingerprint = Trim(device, 128), CreatedAt = Now,
            };
            _db.MatchSubmissions.Add(sub);
            foreach (var s in stored)
                _db.MatchEvidence.Add(new MatchEvidence
                {
                    SubmissionId = sub.Id, MatchId = m.Id, PublicId = s.PublicId, Format = s.Format, Bytes = s.Bytes, Version = s.Version,
                    PerceptualHash = s.PerceptualHash, CreatedAt = Now,
                });
            await FlagAsync(m, sub, stored, existing, ct);

            var other = existing.FirstOrDefault(s => s.EntryId != entryId);
            if (other is null)
            {
                m.Status = MatchStatus.Submitted;
                m.SubmittedAt = Now;
                m.ResponseDeadline = Now.AddMinutes(t.ResponseWindowMinutes);
                post.Add(new MatchResultSubmitted(t.Id, m.Id, entryId));
            }
            else if (other.ScoreA == scoreA && other.ScoreB == scoreB)
            {
                confirm = (scoreA > scoreB ? m.EntryAId!.Value : m.EntryBId!.Value, scoreA, scoreB);
            }
            else
            {
                var dispute = OpenDispute(m, t, null, $"Scores do not match: one side reported {other.ScoreA}-{other.ScoreB}, the other {scoreA}-{scoreB}");
                post.Add(new DisputeOpened(dispute.Id, t.Id, m.Id, true));
            }
            _audit.Record(userId, "match.submit", "TournamentMatch", m.Id.ToString(), new { scoreA, scoreB, evidence = ids.Length, clip = clip is not null }, ip);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { throw new ConflictException("The match changed. Refresh and try again."); }
            await tx.CommitAsync(ct);
        });

        foreach (var e in post) await _events.PublishAsync(e, ct);
        // Matching scores auto-confirm. If this fails after the commit, the tournament clock repairs it.
        if (confirm is { } c) await _engine.ApplyResultAsync(matchId, c.Winner, MatchStatus.Confirmed, c.A, c.B, false, new AdminActor(userId, ip), ct);

        var (fresh, _) = await LoadAsync(matchId, ct);
        return await BuildRoomAsync(fresh, t, v, ct);
    }

    /// <summary>A9: flags only inform the referee. They never change the result.</summary>
    private async Task FlagAsync(TournamentMatch m, MatchSubmission sub, List<StoredEvidence> stored, List<MatchSubmission> existing, CancellationToken ct)
    {
        var hashes = stored.Where(s => !string.IsNullOrEmpty(s.PerceptualHash)).ToList();
        if (hashes.Count > 0)
        {
            var since = Now.AddDays(-180);
            var earlier = await _db.MatchEvidence.AsNoTracking()
                .Where(e => e.MatchId != m.Id && e.PerceptualHash != null && e.CreatedAt >= since)
                .OrderByDescending(e => e.CreatedAt).Take(20000)
                .Select(e => new { e.MatchId, e.PerceptualHash }).ToListAsync(ct);
            foreach (var s in hashes)
            {
                var hit = earlier.Select(e => new { e.MatchId, Distance = PerceptualHash.Distance(s.PerceptualHash, e.PerceptualHash) })
                    .Where(x => x.Distance is <= PerceptualHash.DuplicateDistance).OrderBy(x => x.Distance).FirstOrDefault();
                if (hit is not null)
                    _db.MatchFlags.Add(new MatchFlag
                    {
                        MatchId = m.Id, Kind = MatchFlagKind.DuplicateEvidence, CreatedAt = Now,
                        Detail = $"A screenshot matches evidence from another match ({hit.MatchId.ToString("N")[..8]}, distance {hit.Distance}).",
                    });
            }
        }
        foreach (var other in existing.Where(s => s.EntryId != sub.EntryId))
        {
            if (!string.IsNullOrEmpty(sub.Ip) && sub.Ip == other.Ip)
                _db.MatchFlags.Add(new MatchFlag { MatchId = m.Id, Kind = MatchFlagKind.SameIp, CreatedAt = Now, Detail = "Both sides submitted from the same IP address." });
            if (!string.IsNullOrEmpty(sub.DeviceFingerprint) && sub.DeviceFingerprint == other.DeviceFingerprint)
                _db.MatchFlags.Add(new MatchFlag { MatchId = m.Id, Kind = MatchFlagKind.SameDevice, CreatedAt = Now, Detail = "Both sides submitted from the same device." });
        }
    }

    private Dispute OpenDispute(TournamentMatch m, Tournament t, Guid? openedBy, string reason)
    {
        m.Status = MatchStatus.Disputed;
        m.ResponseDeadline = null;
        var d = new Dispute
        {
            MatchId = m.Id, TournamentId = t.Id, OrganisationId = t.OrganisationId, OpenedByUserId = openedBy, Reason = Trim(reason, 500)!,
            Status = DisputeStatus.Open, OpenedAt = Now, SlaDeadline = Now.Add(Dispute.Sla),
        };
        _db.Disputes.Add(d);
        return d;
    }

    // ---------------- Dispute (player) ----------------

    public async Task<MatchRoomDto> OpenDisputeAsync(Guid matchId, Guid userId, OpenDisputeRequest request, CancellationToken ct = default)
    {
        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length is < 10 or > 500) throw new ValidationException("Tell the referee what went wrong (10 to 500 characters)");
        var (m0, t) = await LoadAsync(matchId, ct);
        var v = RequireCaptain(await ViewerAsync(m0, t, userId, ct));
        if (t.Stage != TournamentStage.Live) throw new BusinessRuleException("This match is not taking results");
        Guid disputeId = Guid.Empty;
        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlRawAsync("EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000", new object[] { $"kv-match-{matchId:N}" }, ct);
            var m = await _db.TournamentMatches.FirstAsync(x => x.Id == matchId, ct);
            if (m.Status == MatchStatus.Disputed) throw new ConflictException("This match is already with a referee");
            if (m.Status != MatchStatus.Submitted) throw new BusinessRuleException("You can dispute once the other side has reported a result");
            if (!await _db.MatchSubmissions.AnyAsync(s => s.MatchId == m.Id && !s.Superseded && s.EntryId != v.Entry!.Id, ct))
                throw new BusinessRuleException("You can dispute once the other side has reported a result");
            var d = OpenDispute(m, t, userId, reason);
            disputeId = d.Id;
            _audit.Record(userId, "match.dispute", "TournamentMatch", m.Id.ToString(), new { disputeId = d.Id }, null);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
        await _events.PublishAsync(new DisputeOpened(disputeId, t.Id, matchId, false), ct);
        var (fresh, _) = await LoadAsync(matchId, ct);
        return await BuildRoomAsync(fresh, t, v, ct);
    }

    // ---------------- Evidence (A10) ----------------

    public async Task<EvidenceDto[]> EvidenceAsync(Guid matchId, Guid viewerId, CancellationToken ct = default)
    {
        var (m, t) = await LoadAsync(matchId, ct);
        var v = await ViewerAsync(m, t, viewerId, ct);
        if (!(v.IsPlayer || v.IsAdmin || v.IsAssignedReferee)) throw new NotFoundException("Match not found");
        return await EvidenceForAsync(_db, _evidence, matchId, ct);
    }

    public static async Task<EvidenceDto[]> EvidenceForAsync(ApplicationDbContext db, IEvidenceStore store, Guid matchId, CancellationToken ct)
    {
        var rows = await db.MatchEvidence.AsNoTracking().Where(e => e.MatchId == matchId)
            .Join(db.MatchSubmissions.AsNoTracking(), e => e.SubmissionId, s => s.Id, (e, s) => new { e.Id, e.SubmissionId, s.EntryId, e.PublicId, e.Format, e.CreatedAt })
            .OrderBy(e => e.CreatedAt).ToListAsync(ct);
        return rows.Select(r =>
        {
            var (url, expires) = store.SignedUrl(r.PublicId, r.Format);
            return new EvidenceDto { Id = r.Id, SubmissionId = r.SubmissionId, EntryId = r.EntryId, Url = url, ExpiresAt = expires, CreatedAt = r.CreatedAt };
        }).ToArray();
    }

    // ---------------- Walkovers (A6) ----------------

    private async Task<TournamentMatch> NoShowMatchAsync(Guid tournamentId, Guid matchId, CancellationToken ct)
    {
        var (m, t) = await LoadAsync(matchId, ct);
        if (m.TournamentId != tournamentId) throw new NotFoundException("Match not found");
        if (t.Stage != TournamentStage.Live) throw new BusinessRuleException("The tournament is not live");
        if (m.Status != MatchStatus.Ready || m.ReadyAt is null) throw new BusinessRuleException("Walkovers are for matches still waiting for players");
        if (Now < m.ReadyAt.Value.AddMinutes(t.NoShowWindowMinutes))
            throw new BusinessRuleException($"Wait until the no-show window ({t.NoShowWindowMinutes} minutes) has passed");
        return m;
    }

    public async Task AwardWalkoverAsync(Guid tournamentId, Guid matchId, Guid winnerEntryId, AdminActor actor, CancellationToken ct = default)
    {
        var m = await NoShowMatchAsync(tournamentId, matchId, ct);
        if (winnerEntryId != m.EntryAId && winnerEntryId != m.EntryBId) throw new ValidationException("Pick one of the two sides as the winner");
        await _engine.ApplyResultAsync(matchId, winnerEntryId, MatchStatus.Walkover, null, null, false, actor, ct);
    }

    public async Task DoubleDisqualifyAsync(Guid tournamentId, Guid matchId, AdminActor actor, CancellationToken ct = default)
    {
        await NoShowMatchAsync(tournamentId, matchId, ct);
        await _engine.ApplyResultAsync(matchId, null, MatchStatus.DoubleDisqualified, null, null, false, actor, ct);
    }

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
