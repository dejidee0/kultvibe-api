using System.Diagnostics;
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

/// <summary>Engine events delivered in the background, as in production.</summary>
public sealed class BackgroundEventsFactory : KultVibeApiFactory
{
    protected override bool BackgroundEngineEvents => true;
}

public class EngineLoadTests : IClassFixture<BackgroundEventsFactory>
{
    private readonly BackgroundEventsFactory _f;
    private readonly ITestOutputHelper _out;

    public EngineLoadTests(BackgroundEventsFactory factory, ITestOutputHelper output)
    {
        _f = factory; _out = output;
    }

    /// <summary>
    /// F load check: draw 128 entries and advance one full round (64 confirmed results with ELO, history,
    /// achievements and audit, each in its own transaction) in under 2 seconds. Notifications follow in the background.
    /// </summary>
    [Fact]
    public async Task Draws_128_and_advances_a_full_round_in_under_two_seconds()
    {
        var actor = new AdminActor(null, null);
        // Warm up EF query compilation and the connection pool on a separate 4-entry tournament through the same
        // draw and result paths: first-query compilation is a one-off per process, not the engine's cost.
        var warmId = await SeedAsync(4);
        using (var warm = _f.Services.CreateScope())
        {
            var e0 = warm.ServiceProvider.GetRequiredService<ITournamentEngine>();
            await e0.GoLiveAsync(warmId, actor);
            var first = await warm.ServiceProvider.GetRequiredService<ApplicationDbContext>().TournamentMatches.AsNoTracking()
                .FirstAsync(m => m.TournamentId == warmId && m.Round == 1);
            await e0.ApplyResultAsync(first.Id, first.EntryAId, MatchStatus.Confirmed, 2, 0, false, actor);
        }

        var tid = await SeedAsync(128);
        using var scope = _f.Services.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<ITournamentEngine>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var watch = Stopwatch.StartNew();
        await engine.GoLiveAsync(tid, actor);
        var drawn = watch.Elapsed;
        var round = await db.TournamentMatches.AsNoTracking().Where(m => m.TournamentId == tid && m.Round == 1).ToListAsync();
        Assert.Equal(64, round.Count);
        foreach (var m in round) await engine.ApplyResultAsync(m.Id, m.EntryAId, MatchStatus.Confirmed, 2, 0, false, actor);
        watch.Stop();
        _out.WriteLine($"Draw {drawn.TotalMilliseconds:F0} ms, draw + round {watch.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(32, await db.TournamentMatches.CountAsync(m => m.TournamentId == tid && m.Round == 2 && m.Status == MatchStatus.Ready));
        Assert.Equal(64, await db.Matches.CountAsync(m => m.TournamentId == tid));
        // The budget is for CI hardware (GitHub sets CI=true); a developer machine only reports the time.
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Draw and one round took {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    /// <summary>A checked-in single-elimination tournament with <paramref name="count"/> fresh players, written directly.</summary>
    private async Task<Guid> SeedAsync(int count)
    {
        var tid = Guid.NewGuid();
        using var seed = _f.Services.CreateScope();
        var db0 = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = Enumerable.Range(0, count).Select(i => new User
        {
            Email = $"load{i}-{tid:N}@example.com", Handle = $"l{i:D3}{tid:N}"[..14], HandleNormalized = $"l{i:D3}{tid:N}"[..14], EmailVerifiedAt = DateTime.UtcNow,
        }).ToList();
        db0.Users.AddRange(users);
        db0.Tournaments.Add(new Tournament
        {
            Id = tid, Title = $"Load {count}", Game = "EA FC", Format = TournamentFormat.SingleElimination, Status = TournamentStatus.CheckIn, Capacity = 128,
            RegisteredCount = count, RegistrationDeadline = DateTime.UtcNow.AddHours(-1), StartsAt = DateTime.UtcNow.AddHours(1), OrganisationId = Organisation.PlatformId,
        });
        db0.TournamentEntries.AddRange(users.Select(u => new TournamentEntry
        {
            TournamentId = tid, UserId = u.Id, CaptainUserId = u.Id, DisplayName = u.Handle!, CheckedInAt = DateTime.UtcNow, Status = EntryStatus.CheckedIn,
        }));
        await db0.SaveChangesAsync();
        return tid;
    }
}
