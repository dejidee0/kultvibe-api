using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Domain.Compete;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>
/// The engine's timers (run every minute by a hosted service, Jobs:TournamentClock): close registration at
/// the deadline, open check-in, confirm unanswered results as uncontested, repair matching double
/// submissions, alert organisers about no-shows, and warn or escalate disputes against the 2-hour SLA.
/// Every step is idempotent, so a missed or repeated tick is harmless.
/// </summary>
public sealed class TournamentClock
{
    private static readonly AdminActor System = new(null, null);

    private readonly ApplicationDbContext _db;
    private readonly ITournamentEngine _engine;
    private readonly EngineEventPublisher _events;
    private readonly TimeProvider _time;
    private readonly ILogger<TournamentClock> _logger;

    public TournamentClock(ApplicationDbContext db, ITournamentEngine engine, EngineEventPublisher events, TimeProvider time, ILogger<TournamentClock> logger)
    {
        _db = db; _engine = engine; _events = events; _time = time; _logger = logger;
    }

    public sealed record TickResult(int RegistrationClosed, int CheckInOpened, int Uncontested, int Repaired, int NoShows, int SlaWarnings, int Escalated);

    public async Task<TickResult> RunOnceAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var closed = 0; var opened = 0; var uncontested = 0; var repaired = 0;

        // Registration closes at the deadline.
        var toClose = await _db.Tournaments.AsNoTracking().Where(t => t.Status == TournamentStatus.Open && t.RegistrationDeadline <= now).Select(t => t.Id).Take(50).ToListAsync(ct);
        foreach (var id in toClose) if (await TryAsync(() => _engine.CloseRegistrationAsync(id, System, ct), "close registration", id)) closed++;

        // Check-in opens CheckInWindowMinutes before the start.
        var toOpen = await _db.Tournaments.AsNoTracking().Where(t => t.Status == TournamentStatus.RegistrationClosed)
            .Select(t => new { t.Id, t.StartsAt, t.CheckInWindowMinutes }).Take(200).ToListAsync(ct);
        foreach (var t in toOpen.Where(t => now >= t.StartsAt.AddMinutes(-t.CheckInWindowMinutes)))
            if (await TryAsync(() => _engine.OpenCheckInAsync(t.Id, System, ct), "open check-in", t.Id)) opened++;

        var live = _db.Tournaments.Where(t => t.Status == TournamentStatus.InProgress).Select(t => t.Id);

        // Unanswered submissions stand as "uncontested" once the response window ends (no ELO change).
        var expired = await _db.TournamentMatches.AsNoTracking()
            .Where(m => m.Status == MatchStatus.Submitted && m.ResponseDeadline != null && m.ResponseDeadline <= now && live.Contains(m.TournamentId))
            .Select(m => new { m.Id, m.EntryAId, m.EntryBId }).Take(100).ToListAsync(ct);
        foreach (var m in expired)
        {
            var subs = await _db.MatchSubmissions.AsNoTracking().Where(s => s.MatchId == m.Id && !s.Superseded).ToListAsync(ct);
            if (subs.Count != 1) continue;
            var s = subs[0];
            var winner = s.ScoreA > s.ScoreB ? m.EntryAId : m.EntryBId;
            if (winner is null) continue;
            if (await TryAsync(() => _engine.ApplyResultAsync(m.Id, winner, MatchStatus.Confirmed, s.ScoreA, s.ScoreB, true, System, ct), "confirm uncontested", m.Id)) uncontested++;
        }

        // Repair: two matching submissions whose confirmation did not complete.
        var pending = await _db.TournamentMatches.AsNoTracking()
            .Where(m => (m.Status == MatchStatus.Submitted || m.Status == MatchStatus.Ready) && live.Contains(m.TournamentId)
                        && _db.MatchSubmissions.Count(s => s.MatchId == m.Id && !s.Superseded) >= 2)
            .Select(m => new { m.Id, m.EntryAId, m.EntryBId }).Take(100).ToListAsync(ct);
        foreach (var m in pending)
        {
            var subs = await _db.MatchSubmissions.AsNoTracking().Where(s => s.MatchId == m.Id && !s.Superseded).ToListAsync(ct);
            if (subs.Select(s => (s.ScoreA, s.ScoreB)).Distinct().Count() != 1) continue;
            var s = subs[0];
            var winner = s.ScoreA > s.ScoreB ? m.EntryAId : m.EntryBId;
            if (winner is null) continue;
            if (await TryAsync(() => _engine.ApplyResultAsync(m.Id, winner, MatchStatus.Confirmed, s.ScoreA, s.ScoreB, false, System, ct), "repair confirmation", m.Id)) repaired++;
        }

        // No-shows: the organiser is alerted once the window passes without both sides reporting ready.
        var ready = await _db.TournamentMatches
            .Where(m => m.Status == MatchStatus.Ready && m.ReadyAt != null && m.NoShowAlertedAt == null && (m.ReadyAAt == null || m.ReadyBAt == null) && live.Contains(m.TournamentId))
            .Join(_db.Tournaments, m => m.TournamentId, t => t.Id, (m, t) => new { M = m, t.NoShowWindowMinutes }).Take(200).ToListAsync(ct);
        var noShows = ready.Where(x => now >= x.M.ReadyAt!.Value.AddMinutes(x.NoShowWindowMinutes)).Select(x => x.M).ToList();
        foreach (var m in noShows) m.NoShowAlertedAt = now;

        // Disputes: a warning under 30 minutes left, escalation once the 2-hour SLA is missed.
        var open = await _db.Disputes.Where(d => (d.Status == DisputeStatus.Open || d.Status == DisputeStatus.Claimed) && (d.SlaWarningSentAt == null || d.EscalatedAt == null)).Take(200).ToListAsync(ct);
        var warnings = open.Where(d => d.SlaWarningSentAt is null && now >= d.SlaDeadline - Dispute.WarningBefore && now < d.SlaDeadline).ToList();
        var escalations = open.Where(d => d.EscalatedAt is null && now >= d.SlaDeadline).ToList();
        foreach (var d in warnings) d.SlaWarningSentAt = now;
        foreach (var d in escalations) { d.EscalatedAt = now; d.SlaWarningSentAt ??= now; }
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException ex)
        {
            // Someone claimed or ruled at the same moment: the next tick picks up whatever still applies.
            _logger.LogInformation(ex, "Tournament clock lost a race; retrying next tick");
            return new TickResult(closed, opened, uncontested, repaired, 0, 0, 0);
        }
        foreach (var m in noShows) await _events.PublishAsync(new NoShowDetected(m.TournamentId, m.Id), ct);
        foreach (var d in warnings) await _events.PublishAsync(new DisputeSlaWarning(d.Id, d.TournamentId, d.MatchId), ct);
        foreach (var d in escalations) await _events.PublishAsync(new DisputeSlaMissed(d.Id, d.TournamentId, d.MatchId), ct);
        return new TickResult(closed, opened, uncontested, repaired, noShows.Count, warnings.Count, escalations.Count);
    }

    private async Task<bool> TryAsync(Func<Task> work, string what, Guid id)
    {
        try
        {
            await work();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Tournament clock could not {What} for {Id}", what, id);
            _db.ChangeTracker.Clear();
            return false;
        }
    }
}
