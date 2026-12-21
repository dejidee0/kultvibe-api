using System.Data.Common;
using System.Diagnostics;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Compete.Engine;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit.Abstractions;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Engine events delivered in the background, as in production, with foreground database time measured.</summary>
public sealed class BackgroundEventsFactory : KultVibeApiFactory
{
    protected override bool BackgroundEngineEvents => true;

    public ForegroundCommands Commands { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            // The production registration (SQL Server with retries) plus a counter; nothing else changes.
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            services.AddDbContext<ApplicationDbContext>(o => o
                .UseSqlServer(ConnectionString, sql => sql.EnableRetryOnFailure(3))
                .AddInterceptors(Commands, Commands.Transactions));
        });
    }
}

/// <summary>Counts database commands (and their time) issued from the measured flow only, not background delivery.</summary>
public sealed class ForegroundCommands : DbCommandInterceptor
{
    public static readonly AsyncLocal<bool> Measuring = new();
    private long _count;
    private long _ticks;

    public long Count => Interlocked.Read(ref _count);
    public TimeSpan Time => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    /// <summary>Begin and commit time (log flushes), which command timings do not include.</summary>
    public ForegroundTransactions Transactions { get; } = new();

    public void Reset()
    {
        Interlocked.Exchange(ref _count, 0);
        Interlocked.Exchange(ref _ticks, 0);
        Transactions.Reset();
    }

    private void Add(TimeSpan duration)
    {
        if (!Measuring.Value) return;
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _ticks, duration.Ticks);
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Add(eventData.Duration);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Add(eventData.Duration);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Add(eventData.Duration);
        return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }
}

public sealed class ForegroundTransactions : DbTransactionInterceptor
{
    private long _begin;
    private long _commit;

    public TimeSpan Begin => TimeSpan.FromTicks(Interlocked.Read(ref _begin));
    public TimeSpan Commit => TimeSpan.FromTicks(Interlocked.Read(ref _commit));

    public void Reset()
    {
        Interlocked.Exchange(ref _begin, 0);
        Interlocked.Exchange(ref _commit, 0);
    }

    public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        if (ForegroundCommands.Measuring.Value) Interlocked.Add(ref _begin, eventData.Duration.Ticks);
        return base.TransactionStartedAsync(connection, eventData, result, cancellationToken);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (ForegroundCommands.Measuring.Value) Interlocked.Add(ref _commit, eventData.Duration.Ticks);
        return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }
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
    /// F load check: draw 128 entries, then advance one full round (64 confirmed results with ELO, history,
    /// achievements and audit, each in its own scope and transaction, as separate requests would be), both when
    /// the round's results arrive together, as they do from 64 match rooms, and when one client confirms them one
    /// after another. The product target is 2 seconds; GitHub's runners do not meet it (3.2–4.0 s together and
    /// 4.3–5.7 s one after another, runner variance about ±25%), so CI guards against regressions at 5 s and 8 s on
    /// the median of three timed runs of each, and the 2 s target is re-measured on the staging server (owner's
    /// decision, Prompt 6). Measured in steady state as on a
    /// running server: a 32-entry tournament is played
    /// to its champion first, so the timing excludes first-call JIT compilation. Notifications are delivered in
    /// the background as in production; the draw's fan-out (a "you are live" notice for 128 players and 64
    /// match-ready notices) drains before the round is timed, since real results arrive only after matches are
    /// played. Each result's own notifications still run alongside the round.
    /// </summary>
    [Fact]
    public async Task Draws_128_and_advances_a_full_round_within_the_CI_budget()
    {
        var actor = new AdminActor(null, null);
        var queue = _f.Services.GetRequiredService<EngineEventQueue>();
        // Steady state: play a separate 32-entry tournament to its champion through the same draw, result, completion
        // and notification paths (31 results), so query compilation, the connection pool and tiered JIT are warm, as
        // on a server that has been running. A fresh process's first calls are a one-off, not the engine's cost.
        var warmId = await SeedAsync(32);
        using (var warm = _f.Services.CreateScope())
            await warm.ServiceProvider.GetRequiredService<ITournamentEngine>().GoLiveAsync(warmId, actor);
        for (var played = 0; played < 31;)
        {
            List<TournamentMatch> ready;
            using (var read = _f.Services.CreateScope())
                ready = await read.ServiceProvider.GetRequiredService<ApplicationDbContext>().TournamentMatches.AsNoTracking()
                    .Where(m => m.TournamentId == warmId && m.Status == MatchStatus.Ready).ToListAsync();
            Assert.NotEmpty(ready);
            foreach (var m in ready)
            {
                using var request = _f.Services.CreateScope();
                await request.ServiceProvider.GetRequiredService<ITournamentEngine>().ApplyResultAsync(m.Id, m.EntryAId, MatchStatus.Confirmed, 2, 0, false, actor);
                played++;
            }
        }
        await DrainAsync(queue);
        // Let background tier-1 recompilation finish before the clock starts.
        await Task.Delay(2000);

        // One client confirming results one after another, then the realistic case: a live round's results arriving
        // together from 64 match rooms. The engine serialises them behind its lock.
        // Three timed runs of each, interleaved so a slow stretch on the runner hits both; the guards use the medians.
        var sequentialRuns = new List<TimeSpan>();
        var togetherRuns = new List<TimeSpan>();
        for (var run = 1; run <= 3; run++)
        {
            sequentialRuns.Add(await MeasureAsync(actor, queue, concurrent: false, run));
            togetherRuns.Add(await MeasureAsync(actor, queue, concurrent: true, run));
        }
        var sequential = Median(sequentialRuns);
        var together = Median(togetherRuns);
        _out.WriteLine($"Results one after another: median draw + round {sequential.TotalMilliseconds:F0} ms (runs {Runs(sequentialRuns)});"
            + $" arriving together: median {together.TotalMilliseconds:F0} ms (runs {Runs(togetherRuns)})");
        // Regression guards for CI hardware (GitHub sets CI=true); a developer machine only reports the times.
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.True(together < TimeSpan.FromSeconds(5), $"Draw and one round (results arriving together): median of three runs {together.TotalMilliseconds:F0} ms ({Runs(togetherRuns)})");
            Assert.True(sequential < TimeSpan.FromSeconds(8), $"Draw and one round (results one after another): median of three runs {sequential.TotalMilliseconds:F0} ms ({Runs(sequentialRuns)})");
        }
    }

    private static TimeSpan Median(List<TimeSpan> runs) => runs.OrderBy(t => t).ElementAt(runs.Count / 2);

    private static string Runs(IEnumerable<TimeSpan> runs) => string.Join(", ", runs.Select(t => $"{t.TotalMilliseconds:F0} ms"));

    /// <summary>Draws a fresh 128-entry bracket and confirms its 64 first-round results; returns draw + round time.</summary>
    private async Task<TimeSpan> MeasureAsync(AdminActor actor, EngineEventQueue queue, bool concurrent, int run)
    {
        var label = $"{(concurrent ? "Arriving together" : "One after another")} #{run}";
        var tid = await SeedAsync(128);
        _f.Commands.Reset();
        ForegroundCommands.Measuring.Value = true;
        var watch = Stopwatch.StartNew();
        using (var scope = _f.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ITournamentEngine>().GoLiveAsync(tid, actor);
        var draw = watch.Elapsed;
        ForegroundCommands.Measuring.Value = false;
        var drawCommands = (_f.Commands.Count, _f.Commands.Time);
        var fanOut = await DrainAsync(queue);

        List<TournamentMatch> round;
        using (var read = _f.Services.CreateScope())
            round = await read.ServiceProvider.GetRequiredService<ApplicationDbContext>().TournamentMatches.AsNoTracking()
                .Where(m => m.TournamentId == tid && m.Round == 1).ToListAsync();
        Assert.Equal(64, round.Count);

        _f.Commands.Reset();
        ForegroundCommands.Measuring.Value = true;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        watch.Restart();
        // Each result is its own request: its own scope, context and transaction.
        async Task ConfirmAsync(TournamentMatch m)
        {
            using var request = _f.Services.CreateScope();
            await request.ServiceProvider.GetRequiredService<ITournamentEngine>().ApplyResultAsync(m.Id, m.EntryAId, MatchStatus.Confirmed, 2, 0, false, actor);
        }
        if (concurrent) await Task.WhenAll(round.Select(m => Task.Run(() => ConfirmAsync(m))));
        else foreach (var m in round) await ConfirmAsync(m);
        var advance = watch.Elapsed;
        ForegroundCommands.Measuring.Value = false;
        var roundCpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        var roundCommands = (_f.Commands.Count, _f.Commands.Time);
        var roundTx = (_f.Commands.Transactions.Begin, _f.Commands.Transactions.Commit);
        var tail = await DrainAsync(queue);

        var total = draw + advance;
        _out.WriteLine($"{label}: draw {draw.TotalMilliseconds:F0} ms ({drawCommands.Count} commands, {drawCommands.Time.TotalMilliseconds:F0} ms in the database)");
        _out.WriteLine($"{label}: round of 64 results {advance.TotalMilliseconds:F0} ms ({roundCommands.Count / 64.0:F1} commands and {roundCommands.Time.TotalMilliseconds / 64:F1} ms in the database per result;"
            + $" begin {roundTx.Begin.TotalMilliseconds / 64:F1} ms and commit {roundTx.Commit.TotalMilliseconds / 64:F1} ms per result; test host CPU {roundCpu.TotalMilliseconds:F0} ms)");
        _out.WriteLine($"{label}: draw + round {total.TotalMilliseconds:F0} ms; background delivery: draw fan-out {fanOut.TotalMilliseconds:F0} ms, round {tail.TotalMilliseconds:F0} ms after the last result");

        using (var check = _f.Services.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(32, await db.TournamentMatches.CountAsync(m => m.TournamentId == tid && m.Round == 2 && m.Status == MatchStatus.Ready));
            Assert.Equal(64, await db.Matches.CountAsync(m => m.TournamentId == tid));
            Assert.Equal(128, await db.EloHistory.CountAsync(h => db.Matches.Any(x => x.Id == h.MatchId && x.TournamentId == tid)));
            // Every result applied exactly once, even under contention.
            Assert.Equal(64, await db.TournamentMatches.CountAsync(m => m.TournamentId == tid && m.Round == 1 && m.ResultAppliedAt != null));
        }
        return total;
    }

    /// <summary>Waits for background delivery to finish; returns how long that took.</summary>
    private static async Task<TimeSpan> DrainAsync(EngineEventQueue queue)
    {
        var watch = Stopwatch.StartNew();
        while (queue.Pending > 0)
        {
            if (watch.Elapsed > TimeSpan.FromMinutes(3)) throw new TimeoutException($"{queue.Pending} engine events still queued");
            await Task.Delay(25);
        }
        return watch.Elapsed;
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
