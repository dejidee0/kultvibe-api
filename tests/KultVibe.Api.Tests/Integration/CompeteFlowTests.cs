using System.Net;
using KultVibe.API.Realtime;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Admin;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Tournaments, results, ELO, ranks, leaderboards, streaks, achievements, notifications and the hub.</summary>
public class CompeteFlowTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public CompeteFlowTests(KultVibeApiFactory factory) => _factory = factory;

    private static readonly SemaphoreSlim AdminLock = new(1, 1);
    private static readonly Dictionary<KultVibeApiFactory, TestPlayer> Admins = new();

    private async Task<TestPlayer> AdminAsync()
    {
        await AdminLock.WaitAsync();
        try
        {
            if (!Admins.TryGetValue(_factory, out var admin)) Admins[_factory] = admin = await _factory.CreateAdminAsync();
            return admin;
        }
        finally { AdminLock.Release(); }
    }

    private async Task<TournamentDetailDto> CreateTournamentAsync(object? body = null)
        => await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", (await AdminAsync()).Token, body ?? Phase2Helpers.TournamentBody())
            .DataAsync<TournamentDetailDto>(HttpStatusCode.Created);

    [Fact]
    public async Task Full_flow_register_record_rank_leaderboard_notify_reverse()
    {
        var admin = await AdminAsync();
        var t = await CreateTournamentAsync();
        Assert.True(t.RegistrationOpen);
        Assert.Equal("Trophy and bragging rights", t.PrizeDescription);

        var a = await _factory.CreatePlayerAsync("Lagos");
        var b = await _factory.CreatePlayerAsync("Abuja");
        var detail = await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", a.Token).DataAsync<TournamentDetailDto>();
        Assert.True(detail.IsRegistered);
        Assert.Equal(1, detail.RegisteredCount);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", a.Token)).StatusCode);
        await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", b.Token).DataAsync<TournamentDetailDto>();

        var mine = await _factory.Send(HttpMethod.Get, "/api/users/me/tournaments", a.Token).DataAsync<MyTournamentDto[]>();
        Assert.Single(mine);

        // Winner must be one of the two players; an unregistered player cannot be recorded.
        var outsider = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/admin/matches", admin.Token,
            new { tournamentId = t.Id, playerAHandle = a.Handle, playerBHandle = b.Handle, winnerHandle = outsider.Handle })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _factory.Send(HttpMethod.Post, "/api/admin/matches", admin.Token,
            new { tournamentId = t.Id, playerAHandle = a.Handle, playerBHandle = outsider.Handle, winnerHandle = a.Handle })).StatusCode);

        var match = await _factory.Send(HttpMethod.Post, "/api/admin/matches", admin.Token,
            new { tournamentId = t.Id, playerAHandle = a.Handle, playerBHandle = "@" + b.Handle, winnerHandle = a.Handle, scoreA = 3, scoreB = 1, evidenceUrl = "https://example.com/clip" })
            .DataAsync<MatchSummaryDto>(HttpStatusCode.Created);
        Assert.Equal(16, match.DeltaA);
        Assert.Equal(-16, match.DeltaB);
        Assert.Equal(a.Handle, match.WinnerHandle);

        var ranksA = await _factory.Send(HttpMethod.Get, "/api/users/me/ranks", a.Token).DataAsync<MyRanksDto>();
        Assert.Equal(1016, ranksA.Ratings.Single().Elo);
        Assert.Equal(1, ranksA.Ratings.Single().Wins);
        Assert.Equal(16, ranksA.History.Single().Delta);
        Assert.Equal(1, ranksA.Streak.Current);
        Assert.True(ranksA.Streak.PlayedToday);
        var ranksB = await _factory.Send(HttpMethod.Get, "/api/users/me/ranks", b.Token).DataAsync<MyRanksDto>();
        Assert.Equal(984, ranksB.Ratings.Single().Elo);

        // Leaderboards: all-time, weekly city board, city rivalry.
        var all = await _factory.Send(HttpMethod.Get, "/api/leaderboards?game=EA%20FC").DataAsync<PagedResult<LeaderboardRowDto>>();
        Assert.Equal(a.Handle, all.Items[0].Player.Handle);
        Assert.Equal(b.Handle, all.Items[1].Player.Handle);
        var lagosWeek = await _factory.Send(HttpMethod.Get, "/api/leaderboards?scope=city&city=lagos&period=weekly").DataAsync<PagedResult<LeaderboardRowDto>>();
        Assert.Contains(lagosWeek.Items, r => r.Player.Handle == a.Handle && r.PeriodGain == 16);
        Assert.DoesNotContain(lagosWeek.Items, r => r.Player.Handle == b.Handle);
        var cities = await _factory.Send(HttpMethod.Get, "/api/leaderboards/cities").DataAsync<CityRivalryDto>();
        Assert.Equal(5, cities.Cities.Length);
        Assert.Equal(16, cities.Cities.Single(c => c.City == "Lagos").EloGained);
        Assert.Equal(0, cities.Cities.Single(c => c.City == "Abuja").EloGained);

        // Notifications (in-app and email) and achievements.
        var notes = await _factory.Send(HttpMethod.Get, "/api/notifications", a.Token).DataAsync<PagedResult<NotificationDto>>();
        Assert.Contains(notes.Items, n => n.Type == "MatchConfirmed");
        Assert.Contains(notes.Items, n => n.Type == "TournamentRegistered");
        Assert.Contains(_factory.NotificationEmail.Sent, e => e.To == a.Email && e.Subject.Contains("Win confirmed"));
        var achievements = await _factory.Send(HttpMethod.Get, "/api/users/me/achievements", a.Token).DataAsync<AchievementDto[]>();
        Assert.True(achievements.Single(x => x.Key == "first-win").Completed);
        Assert.True(achievements.Single(x => x.Key == "first-tournament").Completed);
        Assert.False(achievements.Single(x => x.Key == "ten-wins").Completed);
        Assert.All(achievements, x => Assert.Equal("Pending", x.RewardStatus));

        // Public profile shows the result, never private fields.
        var profileJson = await (await _factory.Send(HttpMethod.Get, $"/api/players/{a.Handle.ToUpperInvariant()}")).Content.ReadAsStringAsync();
        Assert.Contains("\"elo\":1016", profileJson);
        Assert.DoesNotContain(a.Email, profileJson);

        // Correction: a reversing entry, never an edit. Twice is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, $"/api/admin/matches/{match.Id}/reverse", admin.Token, new { reason = "" })).StatusCode);
        var reversal = await _factory.Send(HttpMethod.Post, $"/api/admin/matches/{match.Id}/reverse", admin.Token, new { reason = "Wrong winner entered" })
            .DataAsync<MatchSummaryDto>(HttpStatusCode.Created);
        Assert.True(reversal.IsReversal);
        Assert.Equal(-16, reversal.DeltaA);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, $"/api/admin/matches/{match.Id}/reverse", admin.Token, new { reason = "again" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _factory.Send(HttpMethod.Post, $"/api/admin/matches/{reversal.Id}/reverse", admin.Token, new { reason = "undo" })).StatusCode);
        ranksA = await _factory.Send(HttpMethod.Get, "/api/users/me/ranks", a.Token).DataAsync<MyRanksDto>();
        Assert.Equal(1000, ranksA.Ratings.Single().Elo);
        Assert.Equal(0, ranksA.Ratings.Single().Wins);
        Assert.Equal(2, ranksA.History.Length);
        Assert.Equal(0, ranksA.Streak.Current);

        var list = await _factory.Send(HttpMethod.Get, $"/api/admin/matches?tournamentId={t.Id}", admin.Token).DataAsync<PagedResult<MatchSummaryDto>>();
        Assert.True(list.Items.Single(m => m.Id == match.Id).Reversed);

        // Every admin action is in the audit log.
        var audit = await _factory.Send(HttpMethod.Get, "/api/admin/audit", admin.Token).DataAsync<PagedResult<AuditLogDto>>();
        Assert.Contains(audit.Items, x => x.Action == "tournament.create" && x.EntityId == t.Id.ToString());
        Assert.Contains(audit.Items, x => x.Action == "match.record" && x.EntityId == match.Id.ToString() && x.ActorUserId == admin.Id);
        Assert.Contains(audit.Items, x => x.Action == "match.reverse" && x.EntityId == match.Id.ToString());
    }

    [Fact]
    public async Task Registration_respects_capacity_under_concurrency_and_min_elo()
    {
        var t = await CreateTournamentAsync(Phase2Helpers.TournamentBody(title: "Tiny Cup", capacity: 3));
        var players = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _factory.CreatePlayerAsync()));
        var results = await Task.WhenAll(players.Select(p => _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", p.Token)));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));
        var detail = await _factory.Send(HttpMethod.Get, $"/api/tournaments/{t.Id}").DataAsync<TournamentDetailDto>();
        Assert.Equal(3, detail.RegisteredCount);
        Assert.False(detail.RegistrationOpen);
        Assert.Null(detail.IsRegistered);

        // Withdraw frees a seat.
        var registered = players.First(p => results[Array.IndexOf(players, p)].StatusCode == HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, (await _factory.Send(HttpMethod.Delete, $"/api/tournaments/{t.Id}/registration", registered.Token)).StatusCode);
        detail = await _factory.Send(HttpMethod.Get, $"/api/tournaments/{t.Id}").DataAsync<TournamentDetailDto>();
        Assert.Equal(2, detail.RegisteredCount);

        var ranked = await CreateTournamentAsync(Phase2Helpers.TournamentBody(title: "Pro Night", minElo: 1100));
        var response = await _factory.Send(HttpMethod.Post, $"/api/tournaments/{ranked.Id}/registration", players[0].Token);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("1100", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Tournament_validation_browse_filters_and_updates()
    {
        var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token,
            Phase2Helpers.TournamentBody(capacity: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token,
            Phase2Helpers.TournamentBody(deadline: DateTime.UtcNow.AddDays(5), startsAt: DateTime.UtcNow.AddDays(4)))).StatusCode);

        var t = await CreateTournamentAsync(Phase2Helpers.TournamentBody(title: "Free Fire Friday", game: "Free Fire"));
        var byGame = await _factory.Send(HttpMethod.Get, "/api/tournaments?game=Free%20Fire").DataAsync<PagedResult<TournamentListItemDto>>();
        Assert.Contains(byGame.Items, x => x.Id == t.Id);
        Assert.All(byGame.Items, x => Assert.Equal("Free Fire", x.Game));

        var updated = await _factory.Send(HttpMethod.Put, $"/api/admin/tournaments/{t.Id}", admin.Token,
            new { title = "Free Fire Friday", game = "Free Fire", format = "RoundRobin", capacity = 8, registrationDeadline = DateTime.UtcNow.AddDays(2), startsAt = DateTime.UtcNow.AddDays(3), status = "Cancelled" })
            .DataAsync<TournamentDetailDto>();
        Assert.Equal("Cancelled", updated.Status);
        Assert.Equal("RoundRobin", updated.Format);
        var upcoming = await _factory.Send(HttpMethod.Get, "/api/tournaments").DataAsync<PagedResult<TournamentListItemDto>>();
        Assert.DoesNotContain(upcoming.Items, x => x.Id == t.Id);
    }

    [Fact]
    public async Task Hub_pushes_only_to_the_signed_in_users_group()
    {
        var admin = await AdminAsync();
        var a = await _factory.CreatePlayerAsync("Port Harcourt");
        var b = await _factory.CreatePlayerAsync("Port Harcourt");
        var bystander = await _factory.CreatePlayerAsync("Port Harcourt");

        HubConnection Connect(string? token) => new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "hubs/kultvibe"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                if (token is not null) o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            }).Build();

        await using var anonymous = Connect(null);
        await Assert.ThrowsAnyAsync<Exception>(() => anonymous.StartAsync());

        await using var hubA = Connect(a.Token);
        await using var hubOther = Connect(bystander.Token);
        var matchSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notificationSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaked = false;
        hubA.On<object>("MatchConfirmed", _ => matchSeen.TrySetResult(true));
        hubA.On<object>("NotificationReceived", _ => notificationSeen.TrySetResult(true));
        hubOther.On<object>("MatchConfirmed", _ => leaked = true);
        await hubA.StartAsync();
        await hubOther.StartAsync();

        await _factory.Send(HttpMethod.Post, "/api/admin/matches", admin.Token,
            new { game = "eFootball", playerAHandle = a.Handle, playerBHandle = b.Handle, winnerHandle = b.Handle }).DataAsync<MatchSummaryDto>(HttpStatusCode.Created);

        Assert.True(await matchSeen.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(await notificationSeen.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        await Task.Delay(500);
        Assert.False(leaked);
    }

    [Fact]
    public async Task Tournament_reminders_go_out_once_for_tournaments_starting_within_a_day()
    {
        var soon = await CreateTournamentAsync(Phase2Helpers.TournamentBody(title: "Tonight Cup", deadline: DateTime.UtcNow.AddHours(1), startsAt: DateTime.UtcNow.AddHours(5)));
        var later = await CreateTournamentAsync(Phase2Helpers.TournamentBody(title: "Next Week Cup", deadline: DateTime.UtcNow.AddDays(5), startsAt: DateTime.UtcNow.AddDays(6)));
        var p = await _factory.CreatePlayerAsync();
        await _factory.Send(HttpMethod.Post, $"/api/tournaments/{soon.Id}/registration", p.Token).DataAsync<TournamentDetailDto>();
        await _factory.Send(HttpMethod.Post, $"/api/tournaments/{later.Id}/registration", p.Token).DataAsync<TournamentDetailDto>();

        var job = new TournamentReminderService(_factory.Services.GetRequiredService<IServiceScopeFactory>(), _factory.Clock, NullLogger<TournamentReminderService>.Instance);
        Assert.True(await job.RunOnceAsync(default) >= 1);
        Assert.Contains(_factory.NotificationEmail.Sent, e => e.To == p.Email && e.Subject.Contains("Tonight Cup"));
        Assert.DoesNotContain(_factory.NotificationEmail.Sent, e => e.To == p.Email && e.Subject.Contains("Next Week Cup"));
        var before = _factory.NotificationEmail.Sent.Count(e => e.To == p.Email);
        await job.RunOnceAsync(default);
        Assert.Equal(before, _factory.NotificationEmail.Sent.Count(e => e.To == p.Email));
    }

    [Fact]
    public async Task Admin_manages_roles_ai_budgets_and_reads_users()
    {
        var admin = await AdminAsync();
        var p = await _factory.CreatePlayerAsync();
        var users = await _factory.Send(HttpMethod.Get, $"/api/admin/users?q={p.Handle}", admin.Token).DataAsync<PagedResult<AdminUserDto>>();
        Assert.Equal(p.Id, users.Items.Single().Id);

        var granted = await _factory.Send(HttpMethod.Post, $"/api/admin/users/{p.Id}/roles", admin.Token, new { role = "Referee" }).DataAsync<AdminUserDto>();
        Assert.Contains("Referee", granted.Roles);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, $"/api/admin/users/{p.Id}/roles", admin.Token, new { role = "Referee" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, $"/api/admin/users/{p.Id}/roles", admin.Token, new { role = "King" })).StatusCode);
        var revoked = await _factory.Send(HttpMethod.Delete, $"/api/admin/users/{p.Id}/roles/Referee", admin.Token).DataAsync<AdminUserDto>();
        Assert.DoesNotContain("Referee", revoked.Roles);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _factory.Send(HttpMethod.Delete, $"/api/admin/users/{admin.Id}/roles/Admin", admin.Token)).StatusCode);

        Assert.Empty(await _factory.Send(HttpMethod.Get, "/api/admin/ai/budgets", admin.Token).DataAsync<AiBudgetDto[]>());
        var budget = await _factory.Send(HttpMethod.Put, "/api/admin/ai/budgets/match-coach", admin.Token, new { monthlyLimitUsd = 25, enabled = false }).DataAsync<AiBudgetDto>();
        Assert.False(budget.Enabled);
        using var scope = _factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<IAiBudgetGuard>().IsAllowedAsync("match-coach"));
        Assert.False(await scope.ServiceProvider.GetRequiredService<IAiBudgetGuard>().IsAllowedAsync("unknown-feature"));
        await _factory.Send(HttpMethod.Put, "/api/admin/ai/budgets/match-coach", admin.Token, new { monthlyLimitUsd = 25, enabled = true }).DataAsync<AiBudgetDto>();
        Assert.True(await scope.ServiceProvider.GetRequiredService<IAiBudgetGuard>().IsAllowedAsync("match-coach"));
    }
}
