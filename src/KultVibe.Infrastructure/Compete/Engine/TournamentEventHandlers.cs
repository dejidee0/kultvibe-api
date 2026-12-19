using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>
/// C: engine events to SignalR groups and notifications (in-app, plus Brevo email with the J9 match card
/// where a player must act or a result reaches them). SMS stays off.
/// </summary>
public sealed class TournamentEventHandlers :
    IDomainEventHandler<TournamentStageChanged>, IDomainEventHandler<CheckInOpened>, IDomainEventHandler<BracketUpdated>,
    IDomainEventHandler<TournamentMatchReady>, IDomainEventHandler<MatchResultSubmitted>, IDomainEventHandler<MatchAutoConfirmed>,
    IDomainEventHandler<DisputeOpened>, IDomainEventHandler<DisputeResolved>, IDomainEventHandler<WalkoverAwarded>,
    IDomainEventHandler<EntryEliminated>, IDomainEventHandler<TournamentChampion>, IDomainEventHandler<NoShowDetected>,
    IDomainEventHandler<DisputeSlaWarning>, IDomainEventHandler<DisputeSlaMissed>
{
    private readonly ApplicationDbContext _db;
    private readonly INotificationService _notifications;
    private readonly IRealtimePublisher _realtime;
    private readonly TimeProvider _time;

    public TournamentEventHandlers(ApplicationDbContext db, INotificationService notifications, IRealtimePublisher realtime, TimeProvider time)
    {
        _db = db; _notifications = notifications; _realtime = realtime; _time = time;
    }

    // ---------------- Helpers ----------------

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
    private static string Title(string s) => Cut(s, 140);
    private static string MatchLink(Guid matchId) => $"/dashboard/matches/{matchId}";
    private static string TournamentLink(Guid tournamentId) => $"/compete/{tournamentId}";

    private sealed record MatchContext(Tournament T, TournamentMatch M, EntryRefDto? A, EntryRefDto? B, string Round,
        Dictionary<Guid, List<Guid>> Players, Dictionary<Guid, Guid> Captains)
    {
        public string Label => $"{A?.Name ?? "TBD"} vs {B?.Name ?? "TBD"}";
        public string Context => $"{T.Title} · {Round}";
        public IEnumerable<Guid> AllPlayers => Players.Values.SelectMany(x => x).Distinct();
        public IEnumerable<Guid> PlayersOf(Guid? entryId) => entryId is { } e && Players.TryGetValue(e, out var p) ? p : Enumerable.Empty<Guid>();
        public string Side(Guid? entryId) => entryId == M.EntryAId ? A?.Name ?? "TBD" : B?.Name ?? "TBD";
    }

    private async Task<MatchContext?> LoadMatchAsync(Guid matchId, CancellationToken ct)
    {
        var m = await _db.TournamentMatches.AsNoTracking().FirstOrDefaultAsync(x => x.Id == matchId, ct);
        if (m is null) return null;
        var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == m.TournamentId, ct);
        var all = await _db.TournamentMatches.AsNoTracking().Where(x => x.TournamentId == t.Id)
            .Select(x => new TournamentMatch { Id = x.Id, Section = x.Section, Round = x.Round, GroupNumber = x.GroupNumber, Position = x.Position }).ToListAsync(ct);
        var entries = await _db.TournamentEntries.AsNoTracking().Where(e => e.Id == m.EntryAId || e.Id == m.EntryBId).ToListAsync(ct);
        var refs = await EngineQueries.RefsAsync(_db, entries, ct);
        var players = await EngineQueries.PlayersAsync(_db, entries.Select(e => e.Id).ToArray(), ct);
        return new MatchContext(t, m, m.EntryAId is { } a && refs.TryGetValue(a, out var ra) ? ra : null, m.EntryBId is { } b && refs.TryGetValue(b, out var rb) ? rb : null,
            EngineQueries.RoundLabel(m, all), players, entries.ToDictionary(e => e.Id, e => e.CaptainUserId));
    }

    private MatchEmailCard Card(MatchContext c, string headline, string note, string button = "Open match room")
        => new(headline, c.Context, c.A?.Name ?? "TBD", c.B?.Name ?? "TBD", note, button);

    private async Task MatchEmailAsync(IEnumerable<Guid> users, string type, string title, string body, MatchContext c, MatchEmailCard card, CancellationToken ct)
    {
        foreach (var u in users.Distinct())
            await _notifications.NotifyMatchAsync(u, type, Title(title), Cut(body, 500), MatchLink(c.M.Id), card, ct);
    }

    private async Task InAppAsync(IEnumerable<Guid> users, string type, string title, string body, string link, CancellationToken ct, bool email = false)
    {
        foreach (var u in users.Distinct())
            await _notifications.NotifyAsync(u, type, Title(title), Cut(body, 500), link, email, ct);
    }

    /// <summary>Owner and tournament admins of the organisation; for the KultVibe organisation (no members), the platform admins.</summary>
    private async Task<List<Guid>> ManagersAsync(Tournament t, CancellationToken ct)
    {
        var list = t.OrganisationId is { } org
            ? await _db.OrganisationMembers.AsNoTracking().Where(m => m.OrganisationId == org && (m.Role == OrgMemberRole.Owner || m.Role == OrgMemberRole.TournamentAdmin)).Select(m => m.UserId).ToListAsync(ct)
            : new List<Guid>();
        return list.Count > 0 ? list : await AdminsAsync(ct);
    }

    private Task<List<Guid>> AdminsAsync(CancellationToken ct) => _db.UserRoles.AsNoTracking().Where(r => r.Role == Role.Admin).Select(r => r.UserId).ToListAsync(ct);

    private async Task<string> ConsoleLinkAsync(Tournament t, CancellationToken ct)
    {
        var slug = t.OrganisationId is { } org ? await _db.Organisations.AsNoTracking().Where(o => o.Id == org).Select(o => o.Slug).FirstOrDefaultAsync(ct) : null;
        return slug is null || slug == Organisation.PlatformSlug ? $"/admin/compete" : $"/org/{slug}/tournaments/{t.Id}";
    }

    private async Task PushMatchAsync(MatchContext c, string method, object payload, CancellationToken ct)
    {
        await _realtime.ToGroupAsync(RealtimeGroups.Match(c.M.Id), method, payload, ct);
        foreach (var u in c.AllPlayers) await _realtime.ToUserAsync(u, method, payload, ct);
    }

    // ---------------- Tournament ----------------

    public async Task HandleAsync(TournamentStageChanged e, CancellationToken ct = default)
    {
        await _realtime.ToGroupAsync(RealtimeGroups.Tournament(e.TournamentId), IRealtimePublisher.TournamentStatusChanged,
            new { tournamentId = e.TournamentId, from = e.From.ToString(), stage = e.To.ToString() }, ct);
        if (e.To is not (TournamentStage.Live or TournamentStage.Cancelled or TournamentStage.Completed)) return;
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.TournamentId, ct);
        if (t is null) return;
        var entries = await _db.TournamentEntries.AsNoTracking().Where(x => x.TournamentId == t.Id).ToListAsync(ct);
        var players = await EngineQueries.PlayersAsync(_db, entries.Select(x => x.Id).ToArray(), ct);
        switch (e.To)
        {
            case TournamentStage.Live:
                foreach (var entry in entries.Where(x => x.Status == EntryStatus.Removed))
                    await InAppAsync(players[entry.Id], "TournamentRemoved", $"Missed check-in: {t.Title}", "You did not check in, so you were left out of the bracket.", TournamentLink(t.Id), ct);
                foreach (var entry in entries.Where(x => x.Status == EntryStatus.Active))
                    await InAppAsync(players[entry.Id], "TournamentLive", $"{t.Title} is live", "The bracket is drawn. Your match room opens when your match is ready.", TournamentLink(t.Id), ct);
                break;
            case TournamentStage.Cancelled:
                var registered = await _db.TournamentRegistrations.AsNoTracking().Where(r => r.TournamentId == t.Id).Select(r => r.UserId).ToListAsync(ct);
                await InAppAsync(registered.Concat(players.Values.SelectMany(x => x)), "TournamentCancelled", $"Cancelled: {t.Title}",
                    string.IsNullOrWhiteSpace(t.CancelReason) ? "The organiser cancelled this tournament." : $"The organiser cancelled this tournament: {t.CancelReason}", TournamentLink(t.Id), ct, email: true);
                break;
            case TournamentStage.Completed:
                string Place(int p) => p switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => $"{p}th" };
                foreach (var entry in entries.Where(x => x.FinalPlace is > 1))
                    await InAppAsync(players[entry.Id], "TournamentFinished", $"{t.Title} is over", $"You finished {Place(entry.FinalPlace!.Value)}.", TournamentLink(t.Id), ct);
                await InAppAsync(await ManagersAsync(t, ct), "OrgTournamentCompleted", $"Completed: {t.Title}",
                    t.PrizeDescription is null ? "The bracket is finished." : "The bracket is finished. Mark the prize paid once you have paid it.", await ConsoleLinkAsync(t, ct), ct);
                break;
        }
    }

    public async Task HandleAsync(CheckInOpened e, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.TournamentId, ct);
        if (t is null) return;
        var captains = await _db.TournamentEntries.AsNoTracking().Where(x => x.TournamentId == t.Id && x.CheckedInAt == null && x.Status == EntryStatus.Registered)
            .Select(x => x.CaptainUserId).ToListAsync(ct);
        await InAppAsync(captains, "CheckInOpen", $"Check in now: {t.Title}",
            $"Check-in closes when the tournament starts at {t.StartsAt:HH:mm} UTC. Entries that do not check in are left out of the bracket.", TournamentLink(t.Id), ct, email: true);
    }

    public Task HandleAsync(BracketUpdated e, CancellationToken ct = default)
        => _realtime.ToGroupAsync(RealtimeGroups.Tournament(e.TournamentId), IRealtimePublisher.BracketUpdated, new { tournamentId = e.TournamentId }, ct);

    // ---------------- Matches ----------------

    public async Task HandleAsync(TournamentMatchReady e, CancellationToken ct = default)
    {
        await _realtime.ToGroupAsync(RealtimeGroups.Tournament(e.TournamentId), IRealtimePublisher.MatchReady, new { tournamentId = e.TournamentId, matchId = e.MatchId }, ct);
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null || c.M.Status != MatchStatus.Ready) return;
        await PushMatchAsync(c, IRealtimePublisher.MatchReady, new { tournamentId = c.T.Id, matchId = c.M.Id }, ct);
        await MatchEmailAsync(c.AllPlayers, "MatchReady", $"Your match is ready: {c.Label}", $"{c.Context}. Report ready in the match room within {c.T.NoShowWindowMinutes} minutes.",
            c, Card(c, "Your match is ready", $"Report ready within {c.T.NoShowWindowMinutes} minutes, play, then submit the score with a screenshot."), ct);
    }

    public async Task HandleAsync(MatchResultSubmitted e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null) return;
        await PushMatchAsync(c, IRealtimePublisher.MatchResultSubmitted, new { tournamentId = c.T.Id, matchId = c.M.Id }, ct);
        var opponent = e.EntryId == c.M.EntryAId ? c.M.EntryBId : c.M.EntryAId;
        if (opponent is null || !c.Captains.TryGetValue(opponent.Value, out var captain)) return;
        var sub = await _db.MatchSubmissions.AsNoTracking().Where(s => s.MatchId == c.M.Id && s.EntryId == e.EntryId && !s.Superseded).FirstOrDefaultAsync(ct);
        var score = sub is null ? string.Empty : $" ({sub.ScoreA}-{sub.ScoreB})";
        await MatchEmailAsync(new[] { captain }, "MatchResultSubmitted", $"Confirm the result: {c.Label}",
            $"{c.Side(e.EntryId)} reported a result{score}. Submit the same score to confirm, or dispute it, within {c.T.ResponseWindowMinutes} minutes. If you do nothing it stands.",
            c, Card(c, "Your opponent reported a result", $"Reported{score}. Confirm or dispute within {c.T.ResponseWindowMinutes} minutes, or it stands as reported."), ct);
    }

    public async Task HandleAsync(MatchAutoConfirmed e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null) return;
        await PushMatchAsync(c, IRealtimePublisher.MatchConfirmed, new { tournamentId = c.T.Id, matchId = c.M.Id }, ct);
        var score = c.M.ScoreA is { } a && c.M.ScoreB is { } b ? $" {a}-{b}" : string.Empty;
        var winner = c.Side(c.M.WinnerEntryId);
        await MatchEmailAsync(c.AllPlayers, "MatchConfirmed", $"Result confirmed: {c.Label}", $"Both sides agreed{score}. {winner} goes through.",
            c, Card(c, $"{winner} wins{score}", "Both sides reported the same score, so it is confirmed.", "View the bracket"), ct);
    }

    public async Task HandleAsync(WalkoverAwarded e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null) return;
        await PushMatchAsync(c, IRealtimePublisher.MatchConfirmed, new { tournamentId = c.T.Id, matchId = c.M.Id }, ct);
        var winner = c.Side(e.WinnerEntryId);
        var (headline, note) = c.M.Status switch
        {
            MatchStatus.DoubleDisqualified => ("Both sides disqualified", "Neither side showed up in time, so both are out. ELO does not change."),
            _ when c.M.Uncontested => ($"{winner} wins (uncontested)", "The other side did not respond in time, so the reported result stands. ELO does not change."),
            _ => ($"Walkover to {winner}", "The other side did not show up in time. ELO does not change."),
        };
        await MatchEmailAsync(c.AllPlayers, "MatchWalkover", $"{headline}: {c.T.Title}", note, c, Card(c, headline, note, "View the bracket"), ct);
    }

    public async Task HandleAsync(EntryEliminated e, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.TournamentId, ct);
        if (t is null) return;
        var players = await EngineQueries.PlayersAsync(_db, new[] { e.EntryId }, ct);
        await InAppAsync(players[e.EntryId], "TournamentEliminated", $"Knocked out: {t.Title}", "Your run ends here. Check the bracket for your final place.", TournamentLink(t.Id), ct);
    }

    public async Task HandleAsync(TournamentChampion e, CancellationToken ct = default)
    {
        var t = await _db.Tournaments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.TournamentId, ct);
        if (t is null) return;
        var players = await EngineQueries.PlayersAsync(_db, new[] { e.EntryId }, ct);
        await InAppAsync(players[e.EntryId], "TournamentChampion", $"Champion: {t.Title}",
            t.PrizeDescription is null ? "You won. It's on your profile now." : "You won. It's on your profile now, and the organiser will be in touch about the prize.", TournamentLink(t.Id), ct, email: true);
    }

    public async Task HandleAsync(NoShowDetected e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null) return;
        await _realtime.ToGroupAsync(RealtimeGroups.Tournament(c.T.Id), IRealtimePublisher.BracketUpdated, new { tournamentId = c.T.Id }, ct);
        var link = await ConsoleLinkAsync(c.T, ct);
        await InAppAsync(await ManagersAsync(c.T, ct), "OrgNoShow", $"No-show: {c.Label}",
            $"{c.Context}. The no-show window has passed. Award a walkover or disqualify both sides from the run-day console.", link, ct, email: true);
    }

    // ---------------- Disputes ----------------

    public async Task HandleAsync(DisputeOpened e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        if (c is null) return;
        var payload = new { disputeId = e.DisputeId, tournamentId = c.T.Id, matchId = c.M.Id, automatic = e.Automatic };
        await _realtime.ToGroupAsync(RealtimeGroups.Referees, IRealtimePublisher.DisputeRaised, payload, ct);
        await _realtime.ToGroupAsync(RealtimeGroups.Tournament(c.T.Id), IRealtimePublisher.BracketUpdated, new { tournamentId = c.T.Id }, ct);
        await PushMatchAsync(c, IRealtimePublisher.DisputeRaised, payload, ct);
        var note = e.Automatic ? "The two reported scores do not match." : "A dispute was opened on this result.";
        await MatchEmailAsync(c.AllPlayers, "DisputeOpened", $"Dispute opened: {c.Label}", $"{note} A referee will rule within 2 hours. Keep your evidence ready.",
            c, Card(c, "A referee is on it", $"{note} Expect a ruling within 2 hours."), ct);
        await InAppAsync(await ManagersAsync(c.T, ct), "OrgDispute", $"Dispute: {c.Label}", $"{c.Context}. {note}", await ConsoleLinkAsync(c.T, ct), ct);
    }

    public async Task HandleAsync(DisputeResolved e, CancellationToken ct = default)
    {
        var c = await LoadMatchAsync(e.MatchId, ct);
        var d = await _db.Disputes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.DisputeId, ct);
        if (c is null || d is null) return;
        var payload = new { disputeId = d.Id, tournamentId = c.T.Id, matchId = c.M.Id, ruling = e.Ruling.ToString() };
        await _realtime.ToGroupAsync(RealtimeGroups.Dispute(d.Id), IRealtimePublisher.DisputeResolved, payload, ct);
        await _realtime.ToGroupAsync(RealtimeGroups.Referees, IRealtimePublisher.DisputeResolved, payload, ct);
        await PushMatchAsync(c, IRealtimePublisher.DisputeResolved, payload, ct);
        string headline;
        if (e.Ruling == DisputeRuling.Replay) headline = "Replay ordered";
        else
        {
            var score = d.ScoreA is { } a && d.ScoreB is { } b ? $" {a}-{b}" : string.Empty;
            headline = $"Ruled: {c.Side(d.WinnerEntryId)} wins{score}";
        }
        var reason = d.RuleApplied is null ? d.RulingReason ?? string.Empty : $"{d.RuleApplied}. {d.RulingReason}";
        await MatchEmailAsync(c.AllPlayers, "DisputeRuled", $"{headline}: {c.T.Title}", $"Referee's reason: {reason}", c,
            Card(c, headline, $"Referee's reason: {reason}", e.Ruling == DisputeRuling.Replay ? "Open match room" : "View the bracket"), ct);
    }

    public async Task HandleAsync(DisputeSlaWarning e, CancellationToken ct = default)
    {
        var d = await _db.Disputes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.DisputeId, ct);
        if (d is null || !d.IsOpen) return;
        var payload = new { disputeId = d.Id, matchId = d.MatchId, slaDeadline = d.SlaDeadline, missed = false };
        await _realtime.ToGroupAsync(RealtimeGroups.Referees, IRealtimePublisher.SlaWarning, payload, ct);
        await _realtime.ToGroupAsync(RealtimeGroups.Dispute(d.Id), IRealtimePublisher.SlaWarning, payload, ct);
        if (d.ClaimedByUserId is { } referee)
            await InAppAsync(new[] { referee }, "RefereeSlaWarning", "Under 30 minutes to rule", "A dispute you claimed is close to its 2-hour deadline.", $"/referee/disputes/{d.Id}", ct);
    }

    public async Task HandleAsync(DisputeSlaMissed e, CancellationToken ct = default)
    {
        var d = await _db.Disputes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.DisputeId, ct);
        if (d is null || !d.IsOpen) return;
        var payload = new { disputeId = d.Id, matchId = d.MatchId, slaDeadline = d.SlaDeadline, missed = true };
        await _realtime.ToGroupAsync(RealtimeGroups.Referees, IRealtimePublisher.SlaWarning, payload, ct);
        await _realtime.ToGroupAsync(RealtimeGroups.Dispute(d.Id), IRealtimePublisher.SlaWarning, payload, ct);
        var t = await _db.Tournaments.AsNoTracking().FirstAsync(x => x.Id == d.TournamentId, ct);
        var minutes = (int)Math.Max(0, (_time.GetUtcNow().UtcDateTime - d.OpenedAt).TotalMinutes);
        await InAppAsync(await AdminsAsync(ct), "DisputeEscalated", $"Missed SLA: {t.Title}",
            $"A dispute has waited {minutes} minutes without a ruling{(d.ClaimedByUserId is null ? " and nobody has claimed it" : string.Empty)}. Assign a referee.", "/admin/disputes", ct, email: true);
    }
}
