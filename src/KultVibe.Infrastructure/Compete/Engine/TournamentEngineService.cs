using System.Security.Cryptography;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>Publishes an engine event by its runtime type (IDomainEvents is generic).</summary>
public static class EngineEvents
{
    public static Task PublishAsync(IDomainEvents events, object e, CancellationToken ct) => e switch
    {
        MatchConfirmed x => events.PublishAsync(x, ct),
        TournamentStageChanged x => events.PublishAsync(x, ct),
        BracketUpdated x => events.PublishAsync(x, ct),
        TournamentMatchReady x => events.PublishAsync(x, ct),
        MatchResultSubmitted x => events.PublishAsync(x, ct),
        MatchAutoConfirmed x => events.PublishAsync(x, ct),
        DisputeOpened x => events.PublishAsync(x, ct),
        DisputeResolved x => events.PublishAsync(x, ct),
        WalkoverAwarded x => events.PublishAsync(x, ct),
        EntryEliminated x => events.PublishAsync(x, ct),
        TournamentChampion x => events.PublishAsync(x, ct),
        NoShowDetected x => events.PublishAsync(x, ct),
        DisputeSlaWarning x => events.PublishAsync(x, ct),
        DisputeSlaMissed x => events.PublishAsync(x, ct),
        CheckInOpened x => events.PublishAsync(x, ct),
        AchievementUnlocked x => events.PublishAsync(x, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(e), e.GetType().Name, "Unknown engine event"),
    };
}

public sealed class TournamentEngineService : ITournamentEngine
{
    private readonly ApplicationDbContext _db;
    private readonly IAuditTrail _audit;
    private readonly EngineEventPublisher _events;
    private readonly TimeProvider _time;
    private readonly IAchievementService _achievements;
    private readonly IPayoutService _payouts;
    private readonly IFormatFlags _formats;
    private readonly CompeteAccess _access;
    private readonly ILogger<TournamentEngineService> _logger;

    public TournamentEngineService(ApplicationDbContext db, IAuditTrail audit, EngineEventPublisher events, TimeProvider time, IAchievementService achievements,
        IPayoutService payouts, IFormatFlags formats, CompeteAccess access, ILogger<TournamentEngineService> logger)
    {
        _db = db; _audit = audit; _events = events; _time = time; _achievements = achievements; _payouts = payouts; _formats = formats; _access = access; _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---------------- Reads ----------------

    public async Task<BracketDto> BracketAsync(Guid tournamentId, Guid? viewerId, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tournamentId, ct) ?? throw new NotFoundException("Tournament not found");
        if (t.Status == TournamentStatus.Draft && (viewerId is null || !await _access.CanManageAsync(t, viewerId.Value, ct)))
            throw new NotFoundException("Tournament not found");
        return await BuildBracketAsync(_db, t, viewerId, Now, ct);
    }

    public static async Task<BracketDto> BuildBracketAsync(ApplicationDbContext db, Tournament t, Guid? viewerId, DateTime now, CancellationToken ct)
    {
        var matches = await db.TournamentMatches.AsNoTracking().Where(m => m.TournamentId == t.Id).ToListAsync(ct);
        var entries = await db.TournamentEntries.AsNoTracking().Where(e => e.TournamentId == t.Id).ToListAsync(ct);
        var refs = await EngineQueries.RefsAsync(db, entries, ct);
        var standings = new List<StandingDto>();
        if (matches.Count > 0 && t.Format is TournamentFormat.RoundRobin or TournamentFormat.GroupStage)
        {
            var engine = new BracketEngine(t.Format, BracketOptions.For(t), matches, EngineQueries.Seeds(entries), now);
            foreach (var group in matches.Where(m => m.Section is BracketSection.RoundRobin or BracketSection.Group).GroupBy(m => m.GroupNumber).OrderBy(g => g.Key))
                standings.AddRange(engine.Standings(group.ToList()).Select((r, i) => new StandingDto
                {
                    Group = group.Key, Position = i + 1, Entry = refs[r.EntryId], Played = r.Played, Wins = r.Wins, Losses = r.Losses,
                    ScoreFor = r.ScoreFor, ScoreAgainst = r.ScoreAgainst,
                }));
        }
        Guid? mine = null;
        if (viewerId is not null) mine = (await EngineQueries.EntriesForUserAsync(db, viewerId.Value, t.Id, ct)).Select(e => (Guid?)e.Id).FirstOrDefault();
        int Order(BracketSection s) => s switch { BracketSection.Group or BracketSection.RoundRobin => 0, BracketSection.Winners => 1, BracketSection.Losers => 2, BracketSection.Playoff => 3, _ => 4 };
        return new BracketDto
        {
            TournamentId = t.Id, Format = t.Format.ToString(), Stage = t.Stage.ToString(), EntryType = t.EntryType.ToString(), Drawn = matches.Count > 0,
            Matches = matches.OrderBy(m => Order(m.Section)).ThenBy(m => m.GroupNumber).ThenBy(m => m.Round).ThenBy(m => m.Position)
                .Select(m => EngineQueries.ToDto(m, matches, refs)).ToArray(),
            Standings = standings.ToArray(),
            Champion = t.ChampionEntryId is { } c && refs.TryGetValue(c, out var champ) ? champ : null,
            MyEntryId = mine,
        };
    }

    public async Task<MyMatchDto[]> MyMatchesAsync(Guid userId, CancellationToken ct = default)
    {
        var mine = await EngineQueries.EntriesForUserAsync(_db, userId, null, ct);
        var ids = mine.Select(e => e.Id).ToList();
        if (ids.Count == 0) return Array.Empty<MyMatchDto>();
        var open = new[] { MatchStatus.Pending, MatchStatus.Ready, MatchStatus.Submitted, MatchStatus.Disputed };
        var matches = await _db.TournamentMatches.AsNoTracking()
            .Where(m => open.Contains(m.Status) && ((m.EntryAId != null && ids.Contains(m.EntryAId.Value)) || (m.EntryBId != null && ids.Contains(m.EntryBId.Value))))
            .ToListAsync(ct);
        var tournamentIds = matches.Select(m => m.TournamentId).Distinct().ToList();
        var tournaments = await _db.Tournaments.AsNoTracking().Where(t => tournamentIds.Contains(t.Id) && t.Status == TournamentStatus.InProgress).ToDictionaryAsync(t => t.Id, ct);
        matches = matches.Where(m => tournaments.ContainsKey(m.TournamentId)).ToList();
        if (matches.Count == 0) return Array.Empty<MyMatchDto>();
        var all = await _db.TournamentMatches.AsNoTracking().Where(m => tournaments.Keys.Contains(m.TournamentId))
            .Select(m => new TournamentMatch { Id = m.Id, Section = m.Section, Round = m.Round, GroupNumber = m.GroupNumber, TournamentId = m.TournamentId }).ToListAsync(ct);
        var opponentIds = matches.SelectMany(m => new[] { m.EntryAId, m.EntryBId }).Where(e => e is not null && !ids.Contains(e.Value)).Select(e => e!.Value).Distinct().ToList();
        var opponents = await EngineQueries.RefsAsync(_db, await _db.TournamentEntries.AsNoTracking().Where(e => opponentIds.Contains(e.Id)).ToListAsync(ct), ct);
        var matchIds = matches.Select(m => m.Id).ToList();
        var submitted = await _db.MatchSubmissions.AsNoTracking().Where(s => matchIds.Contains(s.MatchId) && !s.Superseded && ids.Contains(s.EntryId)).Select(s => s.MatchId).ToListAsync(ct);
        var now = Now;
        return matches.Select(m =>
        {
            var t = tournaments[m.TournamentId];
            var mySide = m.EntryAId is { } a && ids.Contains(a) ? 1 : 2;
            var opponent = mySide == 1 ? m.EntryBId : m.EntryAId;
            var action = m.Status is MatchStatus.Ready or MatchStatus.Submitted && !submitted.Contains(m.Id);
            return new MyMatchDto
            {
                MatchId = m.Id, TournamentId = t.Id, TournamentTitle = t.Title, Game = t.Game,
                RoundLabel = EngineQueries.RoundLabel(m, all.Where(x => x.TournamentId == t.Id).ToList()), Status = m.Status.ToString(),
                Opponent = opponent is { } o && opponents.TryGetValue(o, out var r) ? r : null,
                ReadyAt = m.ReadyAt, ResponseDeadline = m.ResponseDeadline, NoShowDeadline = m.ReadyAt?.AddMinutes(t.NoShowWindowMinutes), ActionNeeded = action,
            };
        })
        .OrderByDescending(x => x.ActionNeeded).ThenBy(x => x.Status == nameof(MatchStatus.Pending)).ThenBy(x => x.ReadyAt ?? DateTime.MaxValue)
        .ToArray();
    }

    // ---------------- Lifecycle ----------------

    private async Task<Tournament> LoadAsync(Guid id, CancellationToken ct)
        => await _db.Tournaments.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Tournament not found");

    private static string Verb(TournamentStage to) => to switch
    {
        TournamentStage.Published => "publish", TournamentStage.RegistrationClosed => "close-registration", TournamentStage.CheckIn => "open-check-in",
        TournamentStage.Live => "go-live", TournamentStage.Completed => "complete", TournamentStage.Cancelled => "cancel", _ => to.ToString().ToLowerInvariant(),
    };

    private TournamentStageChanged Move(Tournament t, TournamentStage to, AdminActor actor, object? details = null)
    {
        var from = t.Stage;
        TournamentLifecycle.Move(t, to, Now);
        _audit.Record(actor.UserId, $"tournament.{Verb(to)}", "Tournament", t.Id.ToString(), new { from = from.ToString(), to = to.ToString(), details }, actor.Ip);
        return new TournamentStageChanged(t.Id, from, to);
    }

    public async Task PublishAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        if (t.OrganisationId is { } orgId && !await _db.Organisations.AnyAsync(o => o.Id == orgId && o.Status == OrganisationStatus.Approved, ct))
            throw new BusinessRuleException("Your organisation needs approval before it can publish tournaments");
        if (!FormatFlags.EngineFormats.Contains(t.Format) || !_formats.IsEnabled(t.Format)) throw new BusinessRuleException($"{t.Format} tournaments are switched off for now");
        if (t.RegistrationDeadline <= Now) throw new BusinessRuleException("Registration deadline must be in the future");
        var e = Move(t, TournamentStage.Published, actor);
        await _db.SaveChangesAsync(ct);
        await _events.PublishAsync(e, ct);
    }

    public async Task CloseRegistrationAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        var e = Move(t, TournamentStage.RegistrationClosed, actor);
        await _db.SaveChangesAsync(ct);
        await _events.PublishAsync(e, ct);
    }

    public async Task OpenCheckInAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        var moves = new List<TournamentStageChanged>();
        // Opening check-in while registration is still open closes registration first (two audited steps).
        if (t.Stage == TournamentStage.Published) moves.Add(Move(t, TournamentStage.RegistrationClosed, actor));
        if (!TournamentLifecycle.CanMove(t.Stage, TournamentStage.CheckIn)) Move(t, TournamentStage.CheckIn, actor); // throws the standard message
        await EnsureSoloEntriesAsync(t, ct);
        moves.Add(Move(t, TournamentStage.CheckIn, actor));
        await _db.SaveChangesAsync(ct);
        foreach (var e in moves) await _events.PublishAsync(e, ct);
        await _events.PublishAsync(new CheckInOpened(t.Id), ct);
    }

    /// <summary>Solo registrations made before Prompt 6 (or by the legacy admin path) get their entry.</summary>
    public async Task EnsureSoloEntriesAsync(Tournament t, CancellationToken ct)
    {
        if (t.EntryType != EntryType.Solo) return;
        var missing = await _db.TournamentRegistrations.AsNoTracking().Where(r => r.TournamentId == t.Id)
            .Where(r => !_db.TournamentEntries.Any(e => e.TournamentId == t.Id && e.UserId == r.UserId))
            .Join(_db.Users.AsNoTracking().IgnoreAutoIncludes(), r => r.UserId, u => u.Id, (r, u) => new { r.UserId, r.CreatedAt, u.Handle })
            .ToListAsync(ct);
        foreach (var r in missing)
            _db.TournamentEntries.Add(new TournamentEntry
            {
                TournamentId = t.Id, UserId = r.UserId, CaptainUserId = r.UserId, DisplayName = Trim(r.Handle ?? "player", 40), CreatedAt = r.CreatedAt,
            });
        if (missing.Count > 0) await _db.SaveChangesAsync(ct);
    }

    public async Task GoLiveAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default)
    {
        var post = new List<object>();
        var t0 = await LoadAsync(tournamentId, ct);
        if (!FormatFlags.EngineFormats.Contains(t0.Format) || !_formats.IsEnabled(t0.Format)) throw new BusinessRuleException($"{t0.Format} tournaments are switched off for now");
        if (!TournamentLifecycle.CanMove(t0.Stage, TournamentStage.Live))
            throw new BusinessRuleException($"A tournament cannot go from {TournamentLifecycle.Label(t0.Stage)} to {TournamentLifecycle.Label(TournamentStage.Live)}");
        await EnsureSoloEntriesAsync(t0, ct);

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            post.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var t = await _db.Tournaments.FirstAsync(x => x.Id == tournamentId, ct);
            var entries = await _db.TournamentEntries.Where(e => e.TournamentId == t.Id).ToListAsync(ct);
            var playing = entries.Where(e => e.CheckedInAt is not null && e.Status is EntryStatus.Registered or EntryStatus.CheckedIn).ToList();
            if (playing.Count < BracketMath.MinEntries) throw new BusinessRuleException("At least 2 checked-in entries are needed to go live");
            if (playing.Count > BracketMath.MaxEntries) throw new BusinessRuleException($"A bracket holds at most {BracketMath.MaxEntries} entries");
            var removed = entries.Where(e => e.CheckedInAt is null && e.Status is EntryStatus.Registered or EntryStatus.CheckedIn).ToList();
            foreach (var e in removed) e.Status = EntryStatus.Removed;

            // Seed by per-game ELO (squads: the team average); ties broken by a stored random seed.
            var players = await EngineQueries.PlayersAsync(_db, playing.Select(e => e.Id).ToArray(), ct);
            var userIds = players.Values.SelectMany(x => x).Distinct().ToList();
            var ratings = await _db.PlayerRatings.AsNoTracking().Where(r => r.Game == t.Game && userIds.Contains(r.UserId)).ToDictionaryAsync(r => r.UserId, r => r.Elo, ct);
            foreach (var e in playing)
            {
                var list = players[e.Id].Select(u => ratings.TryGetValue(u, out var elo) ? elo : Elo.StartingRating).DefaultIfEmpty(Elo.StartingRating);
                e.SeedElo = (int)Math.Round(list.Average(), MidpointRounding.AwayFromZero);
            }
            t.BracketSeed = RandomNumberGenerator.GetInt32(int.MaxValue);
            var order = Seeding.Order(playing.Select(e => (e.Id, e.SeedElo)), t.BracketSeed.Value);
            var byId = playing.ToDictionary(e => e.Id);
            for (var i = 0; i < order.Count; i++) { byId[order[i]].Seed = i + 1; byId[order[i]].Status = EntryStatus.Active; }

            var options = BracketOptions.For(t);
            var matches = BracketGenerator.Generate(t.Id, t.Format, order, options);
            var engine = new BracketEngine(t.Format, options, matches, EngineQueries.Seeds(playing), Now);
            engine.Start();
            _db.TournamentMatches.AddRange(matches);
            post.Add(Move(t, TournamentStage.Live, actor, new { entries = playing.Count, removed = removed.Count, matches = matches.Count, seed = t.BracketSeed }));
            post.Add(new BracketUpdated(t.Id));
            post.AddRange(engine.Events.OfType<MatchBecameReady>().Select(r => new TournamentMatchReady(t.Id, r.MatchId)));
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        });
        foreach (var e in post) await _events.PublishAsync(e, ct);
    }

    public async Task CancelAsync(Guid tournamentId, string reason, AdminActor actor, CancellationToken ct = default)
    {
        var text = (reason ?? string.Empty).Trim();
        if (text.Length is < 3 or > 300) throw new ValidationException("Give a reason for cancelling (3 to 300 characters)");
        var t = await LoadAsync(tournamentId, ct);
        var e = Move(t, TournamentStage.Cancelled, actor, new { reason = text });
        t.CancelReason = text;
        var open = await _db.Disputes.Where(d => d.TournamentId == t.Id && (d.Status == DisputeStatus.Open || d.Status == DisputeStatus.Claimed)).ToListAsync(ct);
        foreach (var d in open) d.Status = DisputeStatus.Closed;
        await _db.SaveChangesAsync(ct);
        await _events.PublishAsync(e, ct);
    }

    public async Task MarkPrizePaidAsync(Guid tournamentId, AdminActor actor, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        if (t.Stage != TournamentStage.Completed) throw new BusinessRuleException("Mark the prize paid once the tournament is completed");
        if (t.PrizePaidAt is not null) return;
        t.PrizePaidAt = Now;
        t.PrizePaidByUserId = actor.UserId;
        _audit.Record(actor.UserId, "tournament.prize-paid", "Tournament", t.Id.ToString(), new { t.PrizeDescription }, actor.Ip);
        await _db.SaveChangesAsync(ct);
    }

    // ---------------- Check-in ----------------

    public async Task CheckInAsync(Guid tournamentId, Guid userId, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        if (t.Stage != TournamentStage.CheckIn) throw new BusinessRuleException("Check-in is not open");
        if (Now >= t.StartsAt) throw new BusinessRuleException("Check-in has closed. Ask the organiser.");
        await EnsureSoloEntriesAsync(t, ct);
        var entry = await _db.TournamentEntries.FirstOrDefaultAsync(e => e.TournamentId == t.Id && e.CaptainUserId == userId, ct);
        if (entry is null)
        {
            var member = await _db.TournamentEntryMembers.AnyAsync(m => m.UserId == userId && _db.TournamentEntries.Any(e => e.Id == m.EntryId && e.TournamentId == t.Id), ct);
            throw member ? new BusinessRuleException("Only your captain can check your squad in") : new NotFoundException("You are not registered for this tournament");
        }
        if (entry.CheckedInAt is not null) return;
        entry.CheckedInAt = Now;
        entry.Status = EntryStatus.CheckedIn;
        await _db.SaveChangesAsync(ct);
        await _events.PublishAsync(new BracketUpdated(t.Id), ct);
    }

    public async Task ForceCheckInAsync(Guid tournamentId, Guid entryId, AdminActor actor, CancellationToken ct = default)
    {
        var t = await LoadAsync(tournamentId, ct);
        if (t.Stage != TournamentStage.CheckIn) throw new BusinessRuleException("Check-in is not open");
        var entry = await _db.TournamentEntries.FirstOrDefaultAsync(e => e.Id == entryId && e.TournamentId == t.Id, ct) ?? throw new NotFoundException("Entry not found");
        if (entry.CheckedInAt is not null) return;
        entry.CheckedInAt = Now;
        entry.CheckedInByUserId = actor.UserId;
        entry.Status = EntryStatus.CheckedIn;
        _audit.Record(actor.UserId, "tournament.force-check-in", "Tournament", t.Id.ToString(), new { entryId, entry.DisplayName }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        await _events.PublishAsync(new BracketUpdated(t.Id), ct);
    }

    // ---------------- Results (CMP-10) ----------------

    public async Task ApplyResultAsync(Guid matchId, Guid? winnerEntryId, MatchStatus status, int? scoreA, int? scoreB, bool uncontested, AdminActor actor, CancellationToken ct = default)
    {
        var post = new List<object>();
        var completedTournament = (Guid?)null;
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
        await strategy.ExecuteAsync(async () =>
        {
            post.Clear();
            completedTournament = null;
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // A failed save aborts the whole transaction, so the result's own writes need no savepoint (one round trip
            // fewer per result); achievements below switch it back on because they may clash and roll back alone.
            _db.Database.AutoSavepointsEnabled = false;
            // Serialises rating updates (shared with admin-recorded results) and bracket moves.
            await _db.Database.ExecuteSqlRawAsync("EXEC sp_getapplock @Resource = 'kv-ratings', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000", ct);
            var current = await _db.TournamentMatches.AsNoTracking().FirstOrDefaultAsync(m => m.Id == matchId, ct) ?? throw new NotFoundException("Match not found");
            // Idempotent: a replayed confirmation (or a late timer) changes nothing.
            if (current.ResultAppliedAt is not null || current.IsFinished) return;

            // Fresh rows under the lock: the caller's context may still track older, unchanged copies of this bracket.
            ForgetUnchanged<Tournament>(x => x.Id == current.TournamentId);
            ForgetUnchanged<TournamentMatch>(x => x.TournamentId == current.TournamentId);
            ForgetUnchanged<TournamentEntry>(x => x.TournamentId == current.TournamentId);
            var t = await _db.Tournaments.FirstAsync(x => x.Id == current.TournamentId, ct);
            if (t.Stage != TournamentStage.Live) throw new BusinessRuleException("Results can only be recorded while the tournament is live");
            var matches = await _db.TournamentMatches.Where(m => m.TournamentId == t.Id).ToListAsync(ct);
            var entries = await _db.TournamentEntries.Where(e => e.TournamentId == t.Id).ToListAsync(ct);
            var engine = new BracketEngine(t.Format, BracketOptions.For(t), matches, EngineQueries.Seeds(entries), Now);
            engine.Finish(matchId, winnerEntryId, status, scoreA, scoreB, uncontested);
            var m = matches.Single(x => x.Id == matchId);
            m.ResultAppliedAt = Now;

            var sides = await EngineQueries.PlayersAsync(_db, entries, new[] { m.EntryAId, m.EntryBId }.Where(x => x is not null).Select(x => x!.Value).ToArray(), ct);
            // Walkovers, uncontested results and double disqualifications never change ELO.
            var elo = status is MatchStatus.Confirmed or MatchStatus.Ruled && !uncontested && winnerEntryId is not null
                ? await WriteRatingsAsync(t, m, sides, matches, actor, ct)
                : new List<MatchConfirmed>();

            var byId = entries.ToDictionary(e => e.Id);
            var affected = sides.Values.SelectMany(x => x).ToHashSet();
            // Only what this result can change: match counts and streaks when result rows were written, podiums when it ends.
            var metrics = new HashSet<AchievementMetric>();
            if (elo.Count > 0) metrics.UnionWith(AchievementMetrics.Matches);
            foreach (var ev in engine.Events)
            {
                switch (ev)
                {
                    case MatchBecameReady r:
                        post.Add(new TournamentMatchReady(t.Id, r.MatchId));
                        break;
                    case EntryKnockedOut k when byId.TryGetValue(k.EntryId, out var e):
                        if (e.Status is EntryStatus.Active or EntryStatus.CheckedIn) e.Status = k.Disqualified ? EntryStatus.Disqualified : EntryStatus.Eliminated;
                        post.Add(new EntryEliminated(t.Id, k.EntryId, k.MatchId));
                        break;
                    case BracketFinished f:
                        var placed = await CompleteAsync(t, engine, f, byId, actor, post, ct);
                        foreach (var u in placed) affected.Add(u);
                        metrics.UnionWith(AchievementMetrics.Placements);
                        completedTournament = t.Id;
                        break;
                }
            }
            _audit.Record(actor.UserId, "match.result", "TournamentMatch", m.Id.ToString(), new
            {
                tournamentId = t.Id, status = status.ToString(), winner = winnerEntryId, scoreA, scoreB, uncontested,
                elo = elo.Select(x => new { x.WinnerId, x.WinnerDelta, x.LoserId, x.LoserDelta }),
            }, actor.Ip);
            await _db.SaveChangesAsync(ct);
            _db.Database.AutoSavepointsEnabled = true;
            // Streaks are derived from the result rows written above; achievements are recorded in the same
            // transaction (batched for every affected player) and announced after the commit.
            var unlocked = metrics.Count > 0 ? await _achievements.RecordAsync(affected, metrics, ct) : Array.Empty<AchievementUnlocked>();
            await tx.CommitAsync(ct);

            post.InsertRange(0, elo);
            post.AddRange(unlocked);
            post.Add(new BracketUpdated(t.Id));
            if (status is MatchStatus.Walkover or MatchStatus.DoubleDisqualified || uncontested) post.Add(new WalkoverAwarded(t.Id, m.Id, winnerEntryId));
            if (status == MatchStatus.Confirmed && !uncontested) post.Add(new MatchAutoConfirmed(t.Id, m.Id, false));
        });
        }
        finally { _db.Database.AutoSavepointsEnabled = true; }

        foreach (var e in post)
        {
            try { await _events.PublishAsync(e, ct); }
            catch (Exception ex) { _logger.LogError(ex, "Publishing {Event} failed after a committed result", e.GetType().Name); }
        }
        // CMP-10: the payout step (Prompt 7). A no-op until the wallet ships.
        if (completedTournament is { } done) await _payouts.TournamentCompletedAsync(done, ct);
    }

    private async Task<List<Guid>> CompleteAsync(Tournament t, BracketEngine engine, BracketFinished f, Dictionary<Guid, TournamentEntry> byId, AdminActor actor, List<object> post, CancellationToken ct)
    {
        if (f.ChampionEntryId is { } champ && byId.TryGetValue(champ, out var winner)) winner.Status = EntryStatus.Champion;
        t.ChampionEntryId = f.ChampionEntryId;
        var places = engine.Placements();
        foreach (var (place, entryId) in places) if (byId.TryGetValue(entryId, out var e)) e.FinalPlace = place;

        // Podium on profiles (existing table, one user per place: the player, or the squad captain).
        var previous = await _db.TournamentPlacements.Where(p => p.TournamentId == t.Id).ToListAsync(ct);
        _db.TournamentPlacements.RemoveRange(previous);
        await _db.SaveChangesAsync(ct);
        var placedUsers = new List<Guid>();
        foreach (var (place, entryId) in places.Where(p => p.Place <= 3))
        {
            var e = byId[entryId];
            var user = e.UserId ?? e.CaptainUserId;
            _db.TournamentPlacements.Add(new TournamentPlacement { TournamentId = t.Id, Place = place, UserId = user, AwardedAt = Now });
            placedUsers.Add(user);
        }
        post.Add(Move(t, TournamentStage.Completed, actor, new { champion = f.ChampionEntryId, places = places.Select(p => new { p.Place, p.EntryId }) }));
        if (f.ChampionEntryId is { } c) post.Add(new TournamentChampion(t.Id, c));
        return placedUsers;
    }

    /// <summary>
    /// ELO for a decided match (CMP-11). Solo: the two players. Squads: each member against the opposing
    /// team's average. One result row per player pairing, so streaks and match counts include every member.
    /// </summary>
    private async Task<List<MatchConfirmed>> WriteRatingsAsync(Tournament t, TournamentMatch m, Dictionary<Guid, List<Guid>> players, List<TournamentMatch> all, AdminActor actor, CancellationToken ct)
    {
        var winnerId = m.WinnerEntryId!.Value;
        var loserId = m.LoserEntryId!.Value;
        var winners = players[winnerId];
        var losers = players[loserId];
        if (winners.Count == 0 || losers.Count == 0) return new List<MatchConfirmed>();
        var everyone = winners.Concat(losers).ToList();
        // Home city (for regional boards) and the tracked rating row in one round trip.
        var game = t.Game;
        var rows = await _db.Users.IgnoreAutoIncludes().Where(u => everyone.Contains(u.Id))
            .Select(u => new { u.Id, u.City, u.Region, Rating = _db.PlayerRatings.FirstOrDefault(r => r.UserId == u.Id && r.Game == game) })
            .ToListAsync(ct);
        var users = rows.ToDictionary(r => r.Id, r => (r.City, r.Region));
        var ratings = rows.Where(r => r.Rating is not null).ToDictionary(r => r.Id, r => r.Rating!);
        PlayerRating Rating(Guid id)
        {
            if (ratings.TryGetValue(id, out var r)) return r;
            r = new PlayerRating { UserId = id, Game = t.Game, Elo = Elo.StartingRating, UpdatedAt = Now };
            _db.PlayerRatings.Add(r);
            return ratings[id] = r;
        }
        var winnerAverage = (int)Math.Round(winners.Average(id => Rating(id).Elo), MidpointRounding.AwayFromZero);
        var loserAverage = (int)Math.Round(losers.Average(id => Rating(id).Elo), MidpointRounding.AwayFromZero);
        var delta = new Dictionary<Guid, int>();
        foreach (var w in winners) delta[w] = Elo.Delta(Rating(w).Elo, loserAverage, 1);
        foreach (var l in losers) delta[l] = Elo.Delta(Rating(l).Elo, winnerAverage, 0);

        var aWon = m.WinnerEntryId == m.EntryAId;
        var sideA = aWon ? winners : losers;
        var sideB = aWon ? losers : winners;
        var squad = t.EntryType == EntryType.Squad;
        var label = EngineQueries.RoundLabel(m, all);
        var confirmed = new List<MatchConfirmed>();
        for (var i = 0; i < Math.Max(sideA.Count, sideB.Count); i++)
        {
            var pa = sideA[i % sideA.Count];
            var pb = sideB[i % sideB.Count];
            var row = new Match
            {
                TournamentId = t.Id, Game = t.Game, PlayerAId = pa, PlayerBId = pb, WinnerId = aWon ? pa : pb, ScoreA = m.ScoreA, ScoreB = m.ScoreB,
                RecordedByUserId = actor.UserId, Note = Trim($"{t.Title} · {label}{(squad ? " (squad)" : string.Empty)}", 500), PlayedAt = Now, CreatedAt = Now,
            };
            _db.Matches.Add(row);
            if (i < sideA.Count) History(pa, row);
            if (i < sideB.Count) History(pb, row);
            var (w, l) = aWon ? (pa, pb) : (pb, pa);
            confirmed.Add(new MatchConfirmed(row.Id, t.Game, w, l, delta[w], delta[l], t.Id, false, FromEngine: true));
        }
        foreach (var id in everyone)
        {
            var r = Rating(id);
            r.Elo += delta[id];
            if (winners.Contains(id)) r.Wins++; else r.Losses++;
            r.UpdatedAt = Now;
        }
        return confirmed;

        void History(Guid userId, Match row)
        {
            var before = Rating(userId).Elo;
            var u = users.TryGetValue(userId, out var home) ? home : default;
            _db.EloHistory.Add(new EloHistory
            {
                UserId = userId, Game = t.Game, MatchId = row.Id, Before = before, After = before + delta[userId], Delta = delta[userId],
                City = u.City, Region = u.Region, CreatedAt = Now,
            });
        }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    private void ForgetUnchanged<T>(Func<T, bool> match) where T : class
    {
        foreach (var entry in _db.ChangeTracker.Entries<T>().Where(e => e.State == EntityState.Unchanged && match(e.Entity)).ToList()) entry.State = EntityState.Detached;
    }
}
