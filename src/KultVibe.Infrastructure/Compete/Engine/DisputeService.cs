using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Common;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Infrastructure.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>A7: referee queue (by SLA), claim, rule a result or order a replay, admin oversight.</summary>
public sealed class DisputeService : IDisputeService
{
    private readonly ApplicationDbContext _db;
    private readonly ITournamentEngine _engine;
    private readonly IEvidenceStore _evidence;
    private readonly EngineEventPublisher _events;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;
    private readonly CompeteAccess _access;

    public DisputeService(ApplicationDbContext db, ITournamentEngine engine, IEvidenceStore evidence, EngineEventPublisher events, IAuditTrail audit, TimeProvider time, CompeteAccess access)
    {
        _db = db; _engine = engine; _evidence = evidence; _events = events; _audit = audit; _time = time; _access = access;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---------------- Rows ----------------

    public static async Task<List<DisputeRowDto>> RowsAsync(ApplicationDbContext db, IReadOnlyCollection<Dispute> disputes, DateTime now, CancellationToken ct)
    {
        if (disputes.Count == 0) return new List<DisputeRowDto>();
        var tournamentIds = disputes.Select(d => d.TournamentId).Distinct().ToList();
        var tournaments = await db.Tournaments.AsNoTracking().Where(t => tournamentIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Title, t.Game, t.OrganisationId }).ToDictionaryAsync(t => t.Id, ct);
        var orgIds = tournaments.Values.Where(t => t.OrganisationId != null).Select(t => t.OrganisationId!.Value).Distinct().ToList();
        var orgs = await db.Organisations.AsNoTracking().Where(o => orgIds.Contains(o.Id)).Select(o => new { o.Id, o.Name, o.Slug }).ToDictionaryAsync(o => o.Id, ct);
        var matchIds = disputes.Select(d => d.MatchId).Distinct().ToList();
        var matches = await db.TournamentMatches.AsNoTracking().Where(m => matchIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var skeleton = await db.TournamentMatches.AsNoTracking().Where(m => tournamentIds.Contains(m.TournamentId))
            .Select(m => new TournamentMatch { Id = m.Id, TournamentId = m.TournamentId, Section = m.Section, Round = m.Round, GroupNumber = m.GroupNumber, Position = m.Position })
            .ToListAsync(ct);
        var entryIds = matches.Values.SelectMany(m => new[] { m.EntryAId, m.EntryBId }).Where(e => e is not null).Select(e => e!.Value).Distinct().ToList();
        var refs = await EngineQueries.RefsAsync(db, await db.TournamentEntries.AsNoTracking().Where(e => entryIds.Contains(e.Id)).ToListAsync(ct), ct);
        var referees = await PlayerRefs.LoadAsync(db, disputes.Where(d => d.ClaimedByUserId != null).Select(d => d.ClaimedByUserId!.Value), ct);
        var flags = await db.MatchFlags.AsNoTracking().Where(f => matchIds.Contains(f.MatchId)).GroupBy(f => f.MatchId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return disputes.Select(d =>
        {
            var t = tournaments[d.TournamentId];
            var m = matches[d.MatchId];
            var org = t.OrganisationId is { } o && orgs.TryGetValue(o, out var org0) ? org0 : null;
            return new DisputeRowDto
            {
                Id = d.Id, MatchId = d.MatchId, TournamentId = d.TournamentId, TournamentTitle = t.Title, Game = t.Game,
                OrganisationName = org?.Name, OrganisationSlug = org?.Slug,
                MatchLabel = EngineQueries.MatchLabel(m, refs), RoundLabel = EngineQueries.RoundLabel(m, skeleton.Where(x => x.TournamentId == d.TournamentId).ToList()),
                Reason = d.Reason, Automatic = d.OpenedByUserId is null, Status = d.Status.ToString(), OpenedAt = d.OpenedAt, SlaDeadline = d.SlaDeadline,
                Overdue = d.IsOpen && now > d.SlaDeadline, Escalated = d.EscalatedAt is not null, MissedSla = d.Status != DisputeStatus.Closed && d.MissedSla(now),
                Referee = d.ClaimedByUserId is { } r ? referees.Get(r) : null, Ruling = d.Ruling?.ToString(), RuledAt = d.RuledAt,
                MinutesToRule = d.RuledAt is { } at ? (int)Math.Round((at - d.OpenedAt).TotalMinutes) : null,
                FlagCount = flags.GetValueOrDefault(d.MatchId),
            };
        }).ToList();
    }

    /// <summary>Disputes this referee may handle: inside their scope and not on their own or a teammate's match.</summary>
    private async Task<List<Dispute>> VisibleAsync(Guid refereeId, IQueryable<Dispute> query, CancellationToken ct)
    {
        var list = await query.AsNoTracking().ToListAsync(ct);
        if (await _access.IsAdminAsync(refereeId, ct)) return await WithoutConflictsAsync(refereeId, list, ct);
        var scopes = await _db.RefereeScopes.AsNoTracking().Where(s => s.UserId == refereeId).Select(s => s.OrganisationId).ToListAsync(ct);
        var all = scopes.Count == 0 || scopes.Any(s => s is null);
        list = list.Where(d => all || (d.OrganisationId is not null && scopes.Contains(d.OrganisationId))).ToList();
        return await WithoutConflictsAsync(refereeId, list, ct);
    }

    private async Task<List<Dispute>> WithoutConflictsAsync(Guid refereeId, List<Dispute> list, CancellationToken ct)
    {
        if (list.Count == 0) return list;
        var matchIds = list.Select(d => d.MatchId).Distinct().ToList();
        var matches = await _db.TournamentMatches.AsNoTracking().Where(m => matchIds.Contains(m.Id)).ToListAsync(ct);
        var conflicted = new HashSet<Guid>();
        foreach (var m in matches) if (await _access.RefereeConflictAsync(refereeId, m, ct)) conflicted.Add(m.Id);
        return list.Where(d => !conflicted.Contains(d.MatchId)).ToList();
    }

    // ---------------- Referee ----------------

    public async Task<RefereeQueueDto> QueueAsync(Guid refereeId, string? game, CancellationToken ct = default)
    {
        var now = Now;
        IQueryable<Dispute> q = _db.Disputes.Where(d => d.Status == DisputeStatus.Open);
        if (!string.IsNullOrWhiteSpace(game))
        {
            var g = game.Trim();
            q = q.Where(d => _db.Tournaments.Any(t => t.Id == d.TournamentId && t.Game == g));
        }
        var open = (await VisibleAsync(refereeId, q, ct)).OrderBy(d => d.SlaDeadline).ToList();
        var dayStart = now.Date;
        var ruledToday = await _db.Disputes.AsNoTracking().Where(d => d.RuledByUserId == refereeId && d.RuledAt >= dayStart)
            .Select(d => new { d.OpenedAt, RuledAt = d.RuledAt!.Value }).ToListAsync(ct);
        return new RefereeQueueDto
        {
            Items = (await RowsAsync(_db, open, now, ct)).ToArray(),
            Open = open.Count,
            Overdue = open.Count(d => now > d.SlaDeadline),
            RuledToday = ruledToday.Count,
            AverageMinutesToday = ruledToday.Count == 0 ? null : (int)Math.Round(ruledToday.Average(r => (r.RuledAt - r.OpenedAt).TotalMinutes)),
        };
    }

    public async Task<DisputeRowDto[]> MyCasesAsync(Guid refereeId, CancellationToken ct = default)
    {
        var list = await _db.Disputes.AsNoTracking().Where(d => d.ClaimedByUserId == refereeId && d.Status == DisputeStatus.Claimed).OrderBy(d => d.SlaDeadline).ToListAsync(ct);
        return (await RowsAsync(_db, list, Now, ct)).ToArray();
    }

    public async Task<PagedResult<DisputeRowDto>> HistoryAsync(Guid refereeId, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(50);
        var q = _db.Disputes.AsNoTracking().Where(d => d.RuledByUserId == refereeId);
        var total = await q.CountAsync(ct);
        var list = await q.OrderByDescending(d => d.RuledAt).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<DisputeRowDto> { Items = await RowsAsync(_db, list, Now, ct), Total = total, Page = p, PageSize = size };
    }

    private async Task<(Dispute Dispute, TournamentMatch Match)> LoadForRefereeAsync(Guid disputeId, Guid refereeId, bool track, CancellationToken ct)
    {
        var q = track ? _db.Disputes : _db.Disputes.AsNoTracking();
        var d = await q.FirstOrDefaultAsync(x => x.Id == disputeId, ct) ?? throw new NotFoundException("Dispute not found");
        var m = await _db.TournamentMatches.AsNoTracking().FirstAsync(x => x.Id == d.MatchId, ct);
        var admin = await _access.IsAdminAsync(refereeId, ct);
        if (!admin && !await _access.RefereeCoversAsync(refereeId, d.OrganisationId, ct)) throw new NotFoundException("Dispute not found");
        if (await _access.RefereeConflictAsync(refereeId, m, ct))
            throw new ForbiddenException("You play in this match or with one of its players, so another referee must rule it");
        return (d, m);
    }

    public async Task<DisputeDetailDto> DetailAsync(Guid disputeId, Guid viewerId, CancellationToken ct = default)
    {
        var (d, m) = await LoadForRefereeAsync(disputeId, viewerId, false, ct);
        return await DetailDtoAsync(d, m, viewerId, ct);
    }

    private async Task<DisputeDetailDto> DetailDtoAsync(Dispute d, TournamentMatch m, Guid viewerId, CancellationToken ct)
    {
        var entries = await _db.TournamentEntries.AsNoTracking().Where(e => e.Id == m.EntryAId || e.Id == m.EntryBId).ToListAsync(ct);
        var refs = await EngineQueries.RefsAsync(_db, entries, ct);
        var subs = await _db.MatchSubmissions.AsNoTracking().Where(s => s.MatchId == m.Id && !s.Superseded).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        var counts = await _db.MatchEvidence.AsNoTracking().Where(e => e.MatchId == m.Id).GroupBy(e => e.SubmissionId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var submitters = await PlayerRefs.LoadAsync(_db, subs.Select(s => s.SubmittedByUserId), ct);
        var assigned = d.ClaimedByUserId == viewerId;
        var admin = await _access.IsAdminAsync(viewerId, ct);
        var current = new HashSet<Guid>(subs.Select(s => s.Id));
        var evidence = assigned || admin
            ? (await MatchFlowService.EvidenceForAsync(_db, _evidence, m.Id, ct)).Where(e => current.Contains(e.SubmissionId)).ToArray()
            : Array.Empty<EvidenceDto>();
        var flags = await _db.MatchFlags.AsNoTracking().Where(f => f.MatchId == m.Id).OrderBy(f => f.CreatedAt).ToListAsync(ct);
        return new DisputeDetailDto
        {
            Dispute = (await RowsAsync(_db, new[] { d }, Now, ct))[0],
            A = m.EntryAId is { } a && refs.TryGetValue(a, out var ra) ? ra : null,
            B = m.EntryBId is { } b && refs.TryGetValue(b, out var rb) ? rb : null,
            Submissions = subs.Select(s => new SubmissionDto
            {
                Id = s.Id, EntryId = s.EntryId, SubmittedBy = submitters.Get(s.SubmittedByUserId).Handle, ScoreA = s.ScoreA, ScoreB = s.ScoreB, ClipUrl = s.ClipUrl,
                EvidenceCount = counts.GetValueOrDefault(s.Id), CreatedAt = s.CreatedAt,
            }).ToArray(),
            Evidence = evidence,
            Flags = flags.Select(f => new MatchFlagDto { Kind = f.Kind.ToString(), Detail = f.Detail, CreatedAt = f.CreatedAt }).ToArray(),
            WinnerEntryId = d.WinnerEntryId ?? m.WinnerEntryId, ScoreA = d.ScoreA ?? m.ScoreA, ScoreB = d.ScoreB ?? m.ScoreB,
            RuleApplied = d.RuleApplied, RulingReason = d.RulingReason,
            CanRule = d.Status == DisputeStatus.Claimed && assigned,
        };
    }

    public async Task<DisputeDetailDto> ClaimAsync(Guid disputeId, Guid refereeId, CancellationToken ct = default)
    {
        var (d, m) = await LoadForRefereeAsync(disputeId, refereeId, true, ct);
        if (d.Status == DisputeStatus.Claimed && d.ClaimedByUserId == refereeId) return await DetailDtoAsync(d, m, refereeId, ct);
        if (d.Status != DisputeStatus.Open) throw new ConflictException("Another referee already has this dispute");
        d.Status = DisputeStatus.Claimed;
        d.ClaimedByUserId = refereeId;
        d.ClaimedAt = Now;
        _audit.Record(refereeId, "dispute.claim", "Dispute", d.Id.ToString(), new { d.MatchId }, null);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("Another referee already has this dispute"); }
        return await DetailDtoAsync(d, m, refereeId, ct);
    }

    public async Task<DisputeDetailDto> RuleAsync(Guid disputeId, Guid refereeId, RuleDisputeRequest request, string? ip, CancellationToken ct = default)
    {
        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length is < 10 or > 500) throw new ValidationException("Give a reason for the ruling (10 to 500 characters)");
        var rule = string.IsNullOrWhiteSpace(request.RuleApplied) ? null : request.RuleApplied.Trim();
        if (rule is { Length: > 120 }) throw new ValidationException("Rule applied must be 120 characters or fewer");
        if (!Enum.TryParse<DisputeRuling>(request.Ruling, true, out var ruling) || !Enum.IsDefined(ruling)) throw new ValidationException("Ruling must be Result or Replay");

        var (d, m) = await LoadForRefereeAsync(disputeId, refereeId, true, ct);
        if (d.Status == DisputeStatus.Ruled) throw new ConflictException("This dispute is already ruled");
        if (d.Status != DisputeStatus.Claimed || d.ClaimedByUserId != refereeId) throw new BusinessRuleException("Claim the dispute before ruling it");
        var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == d.TournamentId, ct);
        if (t.Stage != TournamentStage.Live) throw new BusinessRuleException("The tournament is not live");
        var actor = new AdminActor(refereeId, ip);
        var post = new List<object>();

        if (ruling == DisputeRuling.Result)
        {
            if (request.WinnerEntryId is not { } winner || (winner != m.EntryAId && winner != m.EntryBId)) throw new ValidationException("Pick the winning side");
            if (request.ScoreA is < 0 or > MatchFlowService.MaxScore || request.ScoreB is < 0 or > MatchFlowService.MaxScore)
                throw new ValidationException($"Scores must be between 0 and {MatchFlowService.MaxScore}");
            if (request.ScoreA is { } sa && request.ScoreB is { } sb)
            {
                var winnerScore = winner == m.EntryAId ? sa : sb;
                var loserScore = winner == m.EntryAId ? sb : sa;
                if (winnerScore <= loserScore) throw new ValidationException("The winner's score must be higher");
            }
            // Result effects first (idempotent), then the dispute is closed out.
            await _engine.ApplyResultAsync(m.Id, winner, MatchStatus.Ruled, request.ScoreA, request.ScoreB, false, actor, ct);
            d.WinnerEntryId = winner;
            d.ScoreA = request.ScoreA;
            d.ScoreB = request.ScoreB;
        }
        else
        {
            var match = await _db.TournamentMatches.FirstAsync(x => x.Id == m.Id, ct);
            if (match.IsFinished) throw new BusinessRuleException("This match is already decided");
            var subs = await _db.MatchSubmissions.Where(s => s.MatchId == match.Id && !s.Superseded).ToListAsync(ct);
            foreach (var s in subs) s.Superseded = true;
            match.Status = MatchStatus.Ready;
            match.ReadyAt = Now;
            match.ReadyAAt = null; match.ReadyBAt = null;
            match.SubmittedAt = null; match.ResponseDeadline = null; match.NoShowAlertedAt = null;
            match.ScoreA = null; match.ScoreB = null;
            match.ReplayCount++;
            post.Add(new TournamentMatchReady(t.Id, match.Id));
            post.Add(new BracketUpdated(t.Id));
        }
        d.Status = DisputeStatus.Ruled;
        d.Ruling = ruling;
        d.RuleApplied = rule;
        d.RulingReason = reason;
        d.RuledByUserId = refereeId;
        d.RuledAt = Now;
        _audit.Record(refereeId, "dispute.rule", "Dispute", d.Id.ToString(), new
        {
            d.MatchId, ruling = ruling.ToString(), d.WinnerEntryId, d.ScoreA, d.ScoreB, rule, reason, missedSla = d.MissedSla(Now),
        }, ip);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("The dispute changed. Refresh and try again."); }
        post.Insert(0, new DisputeResolved(d.Id, t.Id, m.Id, ruling));
        foreach (var e in post) await _events.PublishAsync(e, ct);
        var fresh = await _db.TournamentMatches.AsNoTracking().FirstAsync(x => x.Id == m.Id, ct);
        return await DetailDtoAsync(d, fresh, refereeId, ct);
    }

    // ---------------- Admin ----------------

    public async Task<PagedResult<DisputeRowDto>> AdminListAsync(string? status, PageQuery page, CancellationToken ct = default)
    {
        var (p, size) = page.Normalised(100);
        var now = Now;
        IQueryable<Dispute> q = _db.Disputes.AsNoTracking();
        q = (status ?? "all").Trim().ToLowerInvariant() switch
        {
            "open" => q.Where(d => d.Status == DisputeStatus.Open || d.Status == DisputeStatus.Claimed),
            "unclaimed" => q.Where(d => d.Status == DisputeStatus.Open),
            "missed" => q.Where(d => d.Status != DisputeStatus.Closed && ((d.RuledAt == null && d.SlaDeadline < now) || (d.RuledAt != null && d.RuledAt > d.SlaDeadline))),
            "ruled" => q.Where(d => d.Status == DisputeStatus.Ruled),
            "closed" => q.Where(d => d.Status == DisputeStatus.Closed),
            _ => q,
        };
        var total = await q.CountAsync(ct);
        var list = await q.OrderBy(d => d.Status == DisputeStatus.Ruled || d.Status == DisputeStatus.Closed).ThenBy(d => d.SlaDeadline)
            .Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<DisputeRowDto> { Items = await RowsAsync(_db, list, now, ct), Total = total, Page = p, PageSize = size };
    }

    public async Task<DisputeRowDto> AssignAsync(Guid disputeId, AssignDisputeRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var handle = (request.RefereeHandle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        var user = await _db.Users.AsNoTracking().IgnoreAutoIncludes().FirstOrDefaultAsync(u => u.HandleNormalized == handle && u.DeletedAt == null, ct)
                   ?? throw new NotFoundException("No player with that handle");
        if (!await _access.IsRefereeAsync(user.Id, ct)) throw new BusinessRuleException("That player is not a referee");
        var d = await _db.Disputes.FirstOrDefaultAsync(x => x.Id == disputeId, ct) ?? throw new NotFoundException("Dispute not found");
        if (!d.IsOpen) throw new BusinessRuleException("Only open disputes can be assigned");
        if (!await _access.RefereeCoversAsync(user.Id, d.OrganisationId, ct)) throw new BusinessRuleException("That referee does not cover this organisation");
        var m = await _db.TournamentMatches.AsNoTracking().FirstAsync(x => x.Id == d.MatchId, ct);
        if (await _access.RefereeConflictAsync(user.Id, m, ct)) throw new BusinessRuleException("That referee plays in this match or with one of its players");
        var previous = d.ClaimedByUserId;
        d.Status = DisputeStatus.Claimed;
        d.ClaimedByUserId = user.Id;
        d.ClaimedAt = Now;
        _audit.Record(actor.UserId, "dispute.assign", "Dispute", d.Id.ToString(), new { referee = user.Id, previous }, actor.Ip);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("The dispute changed. Refresh and try again."); }
        return (await RowsAsync(_db, new[] { d }, Now, ct))[0];
    }
}

/// <summary>B: admin grants and revokes referees and where they may rule. Referee MFA still applies (policy).</summary>
public sealed class RefereeAdminService : IRefereeAdminService
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;
    private readonly ISecurityAlerts? _alerts;
    private readonly KultVibe.Application.Identity.ISessionCutoff? _cutoff;

    public RefereeAdminService(ApplicationDbContext db, IAuditTrail audit, TimeProvider time, ISecurityAlerts? alerts = null, KultVibe.Application.Identity.ISessionCutoff? cutoff = null)
    {
        _db = db; _audit = audit; _time = time; _alerts = alerts; _cutoff = cutoff;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<RefereeDto[]> ListAsync(CancellationToken ct = default)
    {
        var ids = await _db.UserRoles.AsNoTracking().Where(r => r.Role == Role.Referee).Select(r => r.UserId).ToListAsync(ct);
        return await DtosAsync(ids, ct);
    }

    private async Task<RefereeDto[]> DtosAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return Array.Empty<RefereeDto>();
        var refs = await PlayerRefs.LoadAsync(_db, ids, ct);
        var scopes = await _db.RefereeScopes.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToListAsync(ct);
        var orgIds = scopes.Where(s => s.OrganisationId != null).Select(s => s.OrganisationId!.Value).Distinct().ToList();
        var orgs = await _db.Organisations.AsNoTracking().Where(o => orgIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct);
        var rulings = await _db.Disputes.AsNoTracking().Where(d => d.RuledByUserId != null && ids.Contains(d.RuledByUserId.Value))
            .GroupBy(d => d.RuledByUserId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var mfa = await _db.UserMfa.AsNoTracking().Where(x => ids.Contains(x.UserId) && x.EnabledAt != null && x.SecretEncrypted != null).Select(x => x.UserId).ToListAsync(ct);
        return ids.Select(id =>
        {
            var mine = scopes.Where(s => s.UserId == id).ToList();
            return new RefereeDto
            {
                UserId = id, Player = refs.Get(id),
                AllOrganisations = mine.Count == 0 || mine.Any(s => s.OrganisationId is null),
                Organisations = mine.Where(s => s.OrganisationId is { } o && orgs.ContainsKey(o))
                    .Select(s => orgs[s.OrganisationId!.Value]).Select(o => new OrgRefDto { Id = o.Id, Name = o.Name, Slug = o.Slug }).ToArray(),
                Rulings = rulings.GetValueOrDefault(id), MfaEnrolled = mfa.Contains(id),
            };
        }).OrderBy(r => r.Player.Handle).ToArray();
    }

    public async Task<RefereeDto> SetAsync(SetRefereeRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var handle = (request.Handle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        if (handle.Length == 0) throw new ValidationException("Enter the player's handle");
        var user = await _db.Users.FirstOrDefaultAsync(u => u.HandleNormalized == handle && u.DeletedAt == null, ct) ?? throw new NotFoundException("No player with that handle");
        if (!user.IsEmailVerified) throw new BusinessRuleException("Only verified accounts can be given roles");
        var orgIds = (request.OrganisationIds ?? Array.Empty<Guid>()).Distinct().ToArray();
        if (!request.AllOrganisations)
        {
            if (orgIds.Length == 0) throw new ValidationException("Pick at least one organisation, or allow all");
            var found = await _db.Organisations.CountAsync(o => orgIds.Contains(o.Id) && o.Status == OrganisationStatus.Approved, ct);
            if (found != orgIds.Length) throw new ValidationException("Pick approved organisations only");
        }
        var granted = false;
        if (!user.HasRole(Role.Referee))
        {
            user.Roles.Add(new UserRole { UserId = user.Id, Role = Role.Referee, GrantedAt = Now });
            granted = true;
        }
        var existing = await _db.RefereeScopes.Where(s => s.UserId == user.Id).ToListAsync(ct);
        _db.RefereeScopes.RemoveRange(existing);
        if (request.AllOrganisations)
            _db.RefereeScopes.Add(new RefereeScope { UserId = user.Id, OrganisationId = null, GrantedAt = Now, GrantedByUserId = actor.UserId });
        else
            foreach (var o in orgIds) _db.RefereeScopes.Add(new RefereeScope { UserId = user.Id, OrganisationId = o, GrantedAt = Now, GrantedByUserId = actor.UserId });
        _audit.Record(actor.UserId, granted ? "referee.grant" : "referee.scope", "User", user.Id.ToString(),
            new { all = request.AllOrganisations, organisations = request.AllOrganisations ? Array.Empty<Guid>() : orgIds }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        if (granted && _alerts is not null)
            await _alerts.RaiseAsync(ISecurityAlerts.RoleChange, "Role granted: Referee",
                $"Referee was granted for @{user.Handle ?? user.Id.ToString()} by admin {actor.UserId} from {actor.Ip ?? "an unknown address"} at {Now:u}.",
                $"{user.Id}:Referee:granted", ct);
        return (await DtosAsync(new[] { user.Id }, ct))[0];
    }

    public async Task RevokeAsync(Guid userId, AdminActor actor, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new NotFoundException("User not found");
        var role = user.Roles.FirstOrDefault(r => r.Role == Role.Referee) ?? throw new NotFoundException("Does not have the Referee role");
        user.Roles.Remove(role);
        _db.RefereeScopes.RemoveRange(await _db.RefereeScopes.Where(s => s.UserId == userId).ToListAsync(ct));
        // Their claimed cases go back to the queue.
        var claimed = await _db.Disputes.Where(d => d.ClaimedByUserId == userId && d.Status == DisputeStatus.Claimed).ToListAsync(ct);
        foreach (var d in claimed) { d.Status = DisputeStatus.Open; d.ClaimedByUserId = null; d.ClaimedAt = null; }
        // Access tokens issued before now stop working; the next refresh carries the current roles.
        user.TokensValidAfter = Now;
        _audit.Record(actor.UserId, "referee.revoke", "User", user.Id.ToString(), new { released = claimed.Count }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        _cutoff?.Invalidate(user.Id);
        if (_alerts is not null)
            await _alerts.RaiseAsync(ISecurityAlerts.RoleChange, "Role removed: Referee",
                $"Referee was removed for @{user.Handle ?? user.Id.ToString()} by admin {actor.UserId} from {actor.Ip ?? "an unknown address"} at {Now:u}.",
                $"{user.Id}:Referee:removed", ct);
    }
}
