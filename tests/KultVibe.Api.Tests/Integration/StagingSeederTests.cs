using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Domain.Compete;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Prompt 6 E: the staging sample data is guarded by environment name and never reaches Production.</summary>
public class StagingSeederGuardTests
{
    // Points at a server that does not exist: a guard that touched the database would fail with a connection error.
    private static ApplicationDbContext Unreachable() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlServer("Server=tcp:127.0.0.1,1;Database=never;Connect Timeout=1;TrustServerCertificate=True").Options);

    [Theory]
    [InlineData("Production")]
    [InlineData("production")]
    [InlineData("PRODUCTION")]
    public async Task Refuses_production_outright(string environment)
    {
        await using var db = Unreachable();
        await Assert.ThrowsAsync<InvalidOperationException>(() => StagingSeeder.RunAsync(db, environment, TimeProvider.System, NullLogger.Instance));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("")]
    [InlineData("Staging-old")]
    [InlineData("Prod")]
    public async Task Does_nothing_outside_staging(string environment)
    {
        await using var db = Unreachable();
        Assert.False(await StagingSeeder.RunAsync(db, environment, TimeProvider.System, NullLogger.Instance));
    }
}

public class StagingSeederTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _f;

    public StagingSeederTests(KultVibeApiFactory factory) => _f = factory;

    [Fact]
    public async Task Seeds_forty_players_across_every_tier_two_organisations_and_three_tournaments_once()
    {
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
            Assert.True(await StagingSeeder.RunAsync(db, "Staging", time, NullLogger.Instance));
        }

        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var players = await db.Users.AsNoTracking().Where(u => u.Source == "staging-seed").ToListAsync();
            Assert.Equal(StagingSeeder.Players, players.Count);
            // Nobody can sign in as a sample player and no email can reach a real inbox.
            Assert.All(players, u => Assert.Null(u.PasswordHash));
            Assert.All(players, u => Assert.EndsWith(".invalid", u.Email));

            var ids = players.Select(u => u.Id).ToList();
            var ratings = await db.PlayerRatings.AsNoTracking().Where(r => ids.Contains(r.UserId)).Select(r => r.Elo).ToListAsync();
            var tiers = ratings.GroupBy(elo => RankTiers.For(elo, RankThreshold.Defaults).Tier).ToDictionary(g => g.Key, g => g.Count());
            Assert.Equal(RankThreshold.Defaults.Select(t => t.Tier).OrderBy(x => x), tiers.Keys.OrderBy(x => x));
            Assert.All(tiers.Values, count => Assert.Equal(5, count));

            var orgs = await db.Organisations.AsNoTracking().Where(o => o.Slug.StartsWith("staging-")).ToListAsync();
            Assert.Equal(2, orgs.Count);
            Assert.Contains(orgs, o => o.Status == OrganisationStatus.Approved && o.Slug == StagingSeeder.MarkerSlug);
            Assert.Contains(orgs, o => o.Status == OrganisationStatus.Pending);

            var orgIds = orgs.Select(o => (Guid?)o.Id).ToList();
            var tournaments = await db.Tournaments.AsNoTracking().Where(t => orgIds.Contains(t.OrganisationId)).ToListAsync();
            Assert.Equal(3, tournaments.Count);
            Assert.Equal(new[] { TournamentStage.Completed, TournamentStage.Live, TournamentStage.Published }, tournaments.Select(t => t.Stage).OrderBy(s => s.ToString()));

            var live = tournaments.Single(t => t.Stage == TournamentStage.Live);
            var liveMatches = await db.TournamentMatches.AsNoTracking().Where(m => m.TournamentId == live.Id).ToListAsync();
            Assert.Contains(liveMatches, m => m.Status == MatchStatus.Ready);
            Assert.Equal(2, liveMatches.Count(m => m.Status == MatchStatus.Confirmed));

            var done = tournaments.Single(t => t.Stage == TournamentStage.Completed);
            Assert.Equal(TournamentFormat.DoubleElimination, done.Format);
            Assert.NotNull(done.ChampionEntryId);
            Assert.True(await db.TournamentPlacements.AnyAsync(p => p.TournamentId == done.Id && p.Place == 1));
        }

        // Idempotent: a second start adds nothing.
        using (var scope = _f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.True(await StagingSeeder.RunAsync(db, "Staging", scope.ServiceProvider.GetRequiredService<TimeProvider>(), NullLogger.Instance));
            Assert.Equal(StagingSeeder.Players, await db.Users.CountAsync(u => u.Source == "staging-seed"));
            Assert.Equal(2, await db.Organisations.CountAsync(o => o.Slug.StartsWith("staging-")));
        }
    }
}
