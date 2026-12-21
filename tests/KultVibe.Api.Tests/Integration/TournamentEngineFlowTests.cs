using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace KultVibe.Api.Tests.Integration;

/// <summary>
/// F: whole tournaments through the HTTP API: organiser console, registration, check-in, the bracket,
/// players' submissions, the clock, a referee ruling, ELO and the audit trail.
/// </summary>
public class TournamentEngineFlowTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _f;
    private readonly ITestOutputHelper _out;

    public TournamentEngineFlowTests(KultVibeApiFactory factory, ITestOutputHelper output)
    {
        _f = factory; _out = output;
    }

    private async Task DbAsync(Func<ApplicationDbContext, Task> work)
    {
        using var scope = _f.Services.CreateScope();
        await work(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    private async Task<T> DbAsync<T>(Func<ApplicationDbContext, Task<T>> work)
    {
        using var scope = _f.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    /// <summary>Organiser creates and publishes; players register; check-in; go live.</summary>
    private async Task<(Guid Id, string Slug, TestPlayer Organiser, Dictionary<string, TestPlayer> Players)> LiveTournamentAsync(
        int players, string format, TestPlayer admin, bool forceLast = true)
    {
        var organiser = await _f.CreatePlayerAsync();
        var slug = await _f.ApprovedOrgAsync(organiser, admin);
        var created = await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments", organiser.Token, EngineHelpers.OrgTournamentBody(_f, format, capacity: players))
            .DataAsync<ManageTournamentDto>(HttpStatusCode.Created);
        var id = created.Tournament.Id;
        Assert.Equal("Draft", created.Stage);
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Send(HttpMethod.Get, $"/api/tournaments/{id}")).StatusCode);
        Assert.Equal("Published", (await _f.RunAsync(slug, id, "publish", organiser)).Stage);

        var list = new Dictionary<string, TestPlayer>();
        for (var i = 0; i < players; i++)
        {
            var p = await _f.CreatePlayerAsync();
            await _f.Send(HttpMethod.Post, $"/api/tournaments/{id}/registration", p.Token).DataAsync<TournamentDetailDto>();
            list[p.Handle] = p;
        }
        var checkIn = await _f.RunAsync(slug, id, "check-in/open", organiser);
        Assert.Equal("CheckIn", checkIn.Stage);
        var all = list.Values.ToList();
        foreach (var p in forceLast ? all.Take(all.Count - 1) : all)
        {
            var detail = await _f.Send(HttpMethod.Post, $"/api/tournaments/{id}/check-in", p.Token).DataAsync<TournamentDetailDto>();
            Assert.True(detail.MyEntry!.CheckedIn);
        }
        if (forceLast)
        {
            var last = all[^1];
            var entry = checkIn.Entries.Single(e => e.Entry.Name == last.Handle).Entry;
            var forced = await _f.RunAsync(slug, id, $"entries/{entry.Id}/check-in", organiser);
            Assert.True(forced.Entries.Single(e => e.Entry.Id == entry.Id).ForcedCheckIn);
        }
        var live = await _f.RunAsync(slug, id, "go-live", organiser);
        Assert.Equal("Live", live.Stage);
        Assert.True(live.Bracket.Drawn);
        return (id, slug, organiser, list);
    }

    private static TestPlayer Side(Dictionary<string, TestPlayer> players, EntryRefDto entry) => players[entry.Name];

    private async Task PlayAsync(Dictionary<string, TestPlayer> players, BracketMatchDto m, bool aWins, int high = 2, int low = 1)
    {
        var a = Side(players, m.A!);
        var b = Side(players, m.B!);
        await _f.SubmitAsync(a, m.Id, aWins ? high : low, aWins ? low : high);
        var room = await _f.SubmitAsync(b, m.Id, aWins ? low : high, aWins ? high : low);
        Assert.Contains(room.Status, new[] { "Confirmed" });
    }

    [Fact]
    public async Task Eight_player_single_elimination_runs_to_a_champion_with_auto_confirm_walkover_and_ruled_dispute()
    {
        var admin = await _f.SharedAdminAsync();
        var referee = await _f.RefereeAsync(admin);
        var (id, slug, organiser, players) = await LiveTournamentAsync(8, "SingleElimination", admin);

        var bracket = await _f.BracketAsync(id);
        var r1 = bracket.Matches.Where(m => m.Section == "Winners" && m.Round == 1).OrderBy(m => m.Position).ToList();
        Assert.Equal(4, r1.Count);
        Assert.All(r1, m => Assert.Equal("Ready", m.Status));
        Assert.Equal("Quarter-final", r1[0].RoundLabel);
        Assert.Contains(_f.NotificationEmail.Sent, s => s.Subject.Contains("Your match is ready"));

        // 1. Auto-confirm: both captains report the same score.
        await PlayAsync(players, r1[0], aWins: true);

        // 2. Walkover: B never shows; after the no-show window the organiser is alerted, then awards it.
        var wo = r1[1];
        await _f.Send(HttpMethod.Post, $"/api/matches/{wo.Id}/ready", Side(players, wo.A!).Token).DataAsync<MatchRoomDto>();
        var early = await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/matches/{wo.Id}/walkover", organiser.Token, new { winnerEntryId = wo.A!.Id });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
        await DbAsync(db => db.TournamentMatches.Where(m => m.Id == wo.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.ReadyAt, DateTime.UtcNow.AddMinutes(-20))));
        Assert.True((await _f.TickAsync()).NoShows >= 1);
        var console = await _f.Send(HttpMethod.Get, $"/api/orgs/{slug}/tournaments/{id}", organiser.Token).DataAsync<ManageTournamentDto>();
        Assert.True(console.NoShows.Single(n => n.MatchId == wo.Id).Overdue);
        await _f.RunAsync(slug, id, $"matches/{wo.Id}/walkover", organiser, new { winnerEntryId = wo.A!.Id });

        // 3. Dispute: different scores open a dispute automatically; a referee claims and rules.
        var dm = r1[2];
        await _f.SubmitAsync(Side(players, dm.A!), dm.Id, 2, 0);
        var disputed = await _f.SubmitAsync(Side(players, dm.B!), dm.Id, 2, 0);
        Assert.Equal("Disputed", disputed.Status);
        Assert.True(disputed.Dispute!.Automatic);
        var queue = await _f.Send(HttpMethod.Get, "/api/referee/queue", referee.Token).DataAsync<RefereeQueueDto>();
        var row = queue.Items.Single(d => d.MatchId == dm.Id);
        var claimed = await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{row.Id}/claim", referee.Token).DataAsync<DisputeDetailDto>();
        Assert.True(claimed.CanRule);
        Assert.Equal(2, claimed.Evidence.Length);
        var noReason = await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{row.Id}/ruling", referee.Token, new { ruling = "Result", winnerEntryId = dm.A!.Id, scoreA = 2, scoreB = 0, reason = "" });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        var ruled = await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{row.Id}/ruling", referee.Token,
            new { ruling = "Result", winnerEntryId = dm.A!.Id, scoreA = 2, scoreB = 0, ruleApplied = "Rule 4.2: final screen", reason = "Screenshot from side A shows the final score." })
            .DataAsync<DisputeDetailDto>();
        Assert.Equal("Ruled", ruled.Dispute.Status);

        // 4. Uncontested: one side reports, the other never answers; the clock confirms it after the window.
        var um = r1[3];
        await _f.SubmitAsync(Side(players, um.A!), um.Id, 3, 1);
        await DbAsync(db => db.TournamentMatches.Where(m => m.Id == um.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.ResponseDeadline, DateTime.UtcNow.AddMinutes(-1))));
        Assert.True((await _f.TickAsync()).Uncontested >= 1);

        // Semi-finals and final.
        for (var round = 2; round <= 3; round++)
        {
            bracket = await _f.BracketAsync(id);
            foreach (var m in bracket.Matches.Where(m => m.Round == round && m.Status == "Ready")) await PlayAsync(players, m, aWins: true);
        }

        bracket = await _f.BracketAsync(id);
        Assert.NotNull(bracket.Champion);
        Assert.Equal("Completed", bracket.Stage);
        var final = bracket.Matches.Single(m => m.Round == 3);
        Assert.Equal(final.WinnerEntryId, bracket.Champion!.Id);
        var walkover = bracket.Matches.Single(m => m.Id == wo.Id);
        Assert.Equal("Walkover", walkover.Status);
        Assert.True(bracket.Matches.Single(m => m.Id == um.Id).Uncontested);

        // ELO: 5 decided-on-the-pitch matches (auto-confirmed, ruled, two semis, final); the walkover and the uncontested result change nothing.
        var (matchRows, history, woLoserRating) = await DbAsync(async db =>
        {
            var rows = await db.Matches.CountAsync(m => m.TournamentId == id);
            var h = await db.EloHistory.CountAsync(x => db.Matches.Any(m => m.Id == x.MatchId && m.TournamentId == id));
            var loser = Side(players, walkover.B!).Id;
            var rating = await db.PlayerRatings.Where(r => r.UserId == loser).Select(r => (int?)r.Elo).FirstOrDefaultAsync();
            return (rows, h, rating);
        });
        Assert.Equal(5, matchRows);
        Assert.Equal(10, history);
        Assert.True(woLoserRating is null or Elo.StartingRating);
        var champion = players[bracket.Champion.Name];
        var champRating = await DbAsync(db => db.PlayerRatings.Where(r => r.UserId == champion.Id && r.Game == "EA FC").Select(r => r.Elo).SingleAsync());
        Assert.True(champRating > Elo.StartingRating);

        // Audit trail for the whole run.
        var entityIds = bracket.Matches.Select(m => m.Id.ToString()).Append(id.ToString()).Append(row.Id.ToString()).ToList();
        var actions = await DbAsync(db => db.AuditLogs.Where(a => a.EntityId != null && entityIds.Contains(a.EntityId)).Select(a => a.Action).ToListAsync());
        foreach (var action in new[] { "tournament.create", "tournament.publish", "tournament.close-registration", "tournament.open-check-in", "tournament.force-check-in",
                     "tournament.go-live", "match.submit", "match.result", "dispute.claim", "dispute.rule", "tournament.complete" })
            Assert.Contains(action, actions);
        Assert.Equal(7, actions.Count(a => a == "match.result"));

        // Idempotent: replaying a confirmation changes nothing.
        using (var scope = _f.Services.CreateScope())
        {
            var engine = scope.ServiceProvider.GetRequiredService<ITournamentEngine>();
            await engine.ApplyResultAsync(r1[0].Id, r1[0].A!.Id, MatchStatus.Confirmed, 2, 1, false, new AdminActor(null, null));
        }
        Assert.Equal(5, await DbAsync(db => db.Matches.CountAsync(m => m.TournamentId == id)));

        // Profile podium (single elimination decides 1st and 2nd) and the prize mark.
        Assert.Equal(2, await DbAsync(db => db.TournamentPlacements.CountAsync(p => p.TournamentId == id)));
        var paid = await _f.RunAsync(slug, id, "prize-paid", organiser);
        Assert.NotNull(paid.PrizePaidAt);
        Assert.Empty(paid.Actions);
    }

    [Fact]
    public async Task Six_entry_double_elimination_resets_the_grand_final_when_the_losers_side_wins()
    {
        var admin = await _f.SharedAdminAsync();
        var (id, _, _, players) = await LiveTournamentAsync(6, "DoubleElimination", admin, forceLast: false);
        var played = 0;
        for (var guard = 0; guard < 40; guard++)
        {
            var bracket = await _f.BracketAsync(id);
            if (bracket.Champion is not null) break;
            var ready = bracket.Matches.Where(m => m.Status == "Ready").ToList();
            Assert.NotEmpty(ready);
            foreach (var m in ready)
            {
                // The losers-bracket champion takes the first grand final, forcing the reset.
                var aWins = m.Section == "GrandFinal" && m.Round == 1 ? false : m.A!.Seed < m.B!.Seed;
                await PlayAsync(players, m, aWins);
                played++;
            }
        }
        var done = await _f.BracketAsync(id);
        Assert.NotNull(done.Champion);
        var gf = done.Matches.Where(m => m.Section == "GrandFinal").OrderBy(m => m.Round).ToList();
        Assert.Equal(2, gf.Count);
        Assert.Equal(gf[0].B!.Id, gf[0].WinnerEntryId);
        Assert.Equal("Confirmed", gf[1].Status);
        Assert.Equal(gf[1].WinnerEntryId, done.Champion!.Id);
        Assert.Contains(done.Matches, m => m.Section == "Losers");
        Assert.Equal(played, done.Matches.Count(m => m.Status == "Confirmed"));
        _out.WriteLine($"Played {played} matches");
    }

    [Fact]
    public async Task Referee_cannot_rule_a_match_they_play_in_and_replay_resets_the_match()
    {
        var admin = await _f.SharedAdminAsync();
        var (id, _, _, players) = await LiveTournamentAsync(2, "SingleElimination", admin, forceLast: false);
        var m = (await _f.BracketAsync(id)).Matches.Single();
        await _f.SubmitAsync(Side(players, m.A!), m.Id, 1, 0, device: "device-same-1234");
        var room = await _f.SubmitAsync(Side(players, m.B!), m.Id, 1, 0, device: "device-same-1234");
        Assert.Equal("Disputed", room.Status);
        Assert.Empty(room.Flags); // players never see anti-cheat flags

        // A player in the match who is also a referee: not in their queue, and claiming is refused.
        var playerRef = Side(players, m.A!);
        await _f.Send(HttpMethod.Put, "/api/admin/referees", admin.Token, new { handle = playerRef.Handle, allOrganisations = true }).DataAsync<RefereeDto>();
        var client = _f.CreateHttpsClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = playerRef.Email, password = AuthHelpers.Password });
        var (refToken, _) = await client.EnrolMfaAsync(_f, (await login.BodyAsync<KultVibe.Application.Identity.AuthResponse>()).Data!.AccessToken);
        var dispute = await DbAsync(db => db.Disputes.SingleAsync(d => d.MatchId == m.Id));
        var queue = await _f.Send(HttpMethod.Get, "/api/referee/queue", refToken).DataAsync<RefereeQueueDto>();
        Assert.DoesNotContain(queue.Items, d => d.Id == dispute.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{dispute.Id}/claim", refToken)).StatusCode);

        // An independent referee sees the same-device flag and orders a replay.
        var referee = await _f.RefereeAsync(admin);
        var detail = await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{dispute.Id}/claim", referee.Token).DataAsync<DisputeDetailDto>();
        Assert.Contains(detail.Flags, f => f.Kind == "SameDevice");
        var replay = await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{dispute.Id}/ruling", referee.Token, new { ruling = "Replay", reason = "Both screenshots are unreadable; play it again." })
            .DataAsync<DisputeDetailDto>();
        Assert.Equal("Replay", replay.Dispute.Ruling);
        var after = await _f.Send(HttpMethod.Get, $"/api/matches/{m.Id}", Side(players, m.A!).Token).DataAsync<MatchRoomDto>();
        Assert.Equal("Ready", after.Status);
        Assert.Empty(after.Submissions);
        Assert.True(after.CanSubmit);
    }

    [Fact]
    public async Task Clock_closes_registration_opens_check_in_and_escalates_missed_disputes()
    {
        var admin = await _f.SharedAdminAsync();
        var organiser = await _f.CreatePlayerAsync();
        var slug = await _f.ApprovedOrgAsync(organiser, admin);
        var id = (await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments", organiser.Token, EngineHelpers.OrgTournamentBody(_f)).DataAsync<ManageTournamentDto>(HttpStatusCode.Created)).Tournament.Id;
        await _f.RunAsync(slug, id, "publish", organiser);
        var p = await _f.CreatePlayerAsync();
        await _f.Send(HttpMethod.Post, $"/api/tournaments/{id}/registration", p.Token).DataAsync<TournamentDetailDto>();

        // Deadline passed and the start is 10 minutes away: one tick closes registration and opens check-in.
        await DbAsync(db => db.Tournaments.Where(t => t.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.RegistrationDeadline, DateTime.UtcNow.AddMinutes(-1)).SetProperty(t => t.StartsAt, DateTime.UtcNow.AddMinutes(10))));
        var tick = await _f.TickAsync();
        Assert.True(tick.RegistrationClosed >= 1 && tick.CheckInOpened >= 1);
        var detail = await _f.Send(HttpMethod.Get, $"/api/tournaments/{id}", p.Token).DataAsync<TournamentDetailDto>();
        Assert.Equal("CheckIn", detail.Stage);
        Assert.True(detail.CanCheckIn);

        // A dispute past its SLA is escalated once, with a warning first.
        var (live, _, _, players) = await LiveTournamentAsync(2, "SingleElimination", admin, forceLast: false);
        var m = (await _f.BracketAsync(live)).Matches.Single();
        await _f.SubmitAsync(Side(players, m.A!), m.Id, 1, 0);
        await _f.SubmitAsync(Side(players, m.B!), m.Id, 1, 0);
        await DbAsync(db => db.Disputes.Where(d => d.MatchId == m.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.SlaDeadline, DateTime.UtcNow.AddMinutes(10))));
        Assert.True((await _f.TickAsync()).SlaWarnings >= 1);
        await DbAsync(db => db.Disputes.Where(d => d.MatchId == m.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.SlaDeadline, DateTime.UtcNow.AddMinutes(-1))));
        Assert.True((await _f.TickAsync()).Escalated >= 1);
        Assert.Equal(0, (await _f.TickAsync()).Escalated);
        var missed = await _f.Send(HttpMethod.Get, "/api/admin/disputes?status=missed", admin.Token).DataAsync<KultVibe.Shared.Wrappers.PagedResult<DisputeRowDto>>();
        Assert.Contains(missed.Items, d => d.MatchId == m.Id && d.Escalated && d.Overdue);
    }
}
