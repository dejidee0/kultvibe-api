using System.Diagnostics;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;

namespace KultVibe.Api.Tests.Unit;

/// <summary>Prompt 6 A2/A3: generation for every format and size, byes, progression and champions.</summary>
public class BracketEngineTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 18, 0, 0, DateTimeKind.Utc);
    private static readonly int[] Sizes = { 2, 3, 5, 8, 13, 16, 64, 128 };
    private static readonly TournamentFormat[] Formats =
        { TournamentFormat.SingleElimination, TournamentFormat.DoubleElimination, TournamentFormat.RoundRobin, TournamentFormat.GroupStage };

    public static IEnumerable<object[]> FormatSizes() => from f in Formats from n in Sizes select new object[] { f, n };

    private static (List<Guid> Entries, Dictionary<Guid, int> Seeds) Entries(int n)
    {
        var entries = Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList();
        return (entries, entries.Select((e, i) => (e, i + 1)).ToDictionary(x => x.e, x => x.Item2));
    }

    [Theory]
    [MemberData(nameof(FormatSizes))]
    public void Every_entry_is_drawn_once_and_the_bracket_runs_to_the_top_seed(TournamentFormat format, int n)
    {
        var (entries, seeds) = Entries(n);
        var options = new BracketOptions();
        var matches = BracketGenerator.Generate(Guid.NewGuid(), format, entries, options);

        AssertFirstRoundCoverage(format, matches, entries, options);

        var engine = new BracketEngine(format, options, matches, seeds, Now);
        engine.Start();
        AssertNoImpossibleMatches(engine.Matches);

        var played = 0;
        while (!engine.IsFinished)
        {
            var ready = engine.Matches.Where(m => m.Status == MatchStatus.Ready).OrderBy(m => m.Section).ThenBy(m => m.Round).ThenBy(m => m.Position).FirstOrDefault();
            Assert.True(ready is not null, $"{format} {n}: stalled with no ready match");
            var winner = seeds[ready!.EntryAId!.Value] < seeds[ready.EntryBId!.Value] ? ready.EntryAId : ready.EntryBId;
            engine.Finish(ready.Id, winner, MatchStatus.Confirmed, winner == ready.EntryAId ? 2 : 0, winner == ready.EntryAId ? 0 : 2);
            AssertNoImpossibleMatches(engine.Matches);
            Assert.True(++played < 20_000);
        }

        Assert.Equal(entries[0], engine.ChampionEntryId);
        Assert.All(engine.Matches, m => Assert.True(m.IsFinished, $"{m.Section} R{m.Round} P{m.Position} left {m.Status}"));
        Assert.Equal(ExpectedPlayed(format, n, options, entries), played);
        Assert.Equal(1, engine.Placements().Count(p => p.Place == 1));
    }

    private static int ExpectedPlayed(TournamentFormat format, int n, BracketOptions options, List<Guid> entries) => format switch
    {
        TournamentFormat.SingleElimination => n - 1,
        // Every entry but the champion loses twice; the top seed never loses, so there is no reset.
        TournamentFormat.DoubleElimination => 2 * n - 2,
        TournamentFormat.RoundRobin => n * (n - 1) / 2,
        TournamentFormat.GroupStage => BracketGenerator.Groups(entries, options.GroupSize).Sum(g => g.Count * (g.Count - 1) / 2)
                                       + Math.Max(0, BracketGenerator.Qualifiers(BracketGenerator.Groups(entries, options.GroupSize), options.GroupAdvance) - 1),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private static void AssertFirstRoundCoverage(TournamentFormat format, List<TournamentMatch> matches, List<Guid> entries, BracketOptions options)
    {
        if (format is TournamentFormat.SingleElimination or TournamentFormat.DoubleElimination)
        {
            var first = matches.Where(m => m.Section == BracketSection.Winners && m.Round == 1).ToList();
            var drawn = first.SelectMany(m => new[] { m.EntryAId, m.EntryBId }).Where(e => e is not null).Select(e => e!.Value).ToList();
            Assert.Equal(entries.Count, drawn.Count);
            Assert.Equal(entries.OrderBy(e => e), drawn.OrderBy(e => e));
            Assert.DoesNotContain(first, m => m.SlotA == SlotState.Empty && m.SlotB == SlotState.Empty);
            var size = BracketMath.NextPowerOfTwo(entries.Count);
            Assert.Equal(size - entries.Count, first.Count(m => m.SlotA == SlotState.Empty || m.SlotB == SlotState.Empty));
            // Byes go to the top seeds.
            var byeEntries = first.Where(m => m.SlotA == SlotState.Empty || m.SlotB == SlotState.Empty).Select(m => m.EntryAId ?? m.EntryBId).ToList();
            Assert.Equal(entries.Take(size - entries.Count).OrderBy(e => e), byeEntries.Select(e => e!.Value).OrderBy(e => e));
            return;
        }

        var groups = format == TournamentFormat.RoundRobin ? new List<List<Guid>> { entries } : BracketGenerator.Groups(entries, options.GroupSize);
        Assert.Equal(entries.Count, groups.Sum(g => g.Count));
        Assert.Equal(entries.Count, groups.SelectMany(g => g).Distinct().Count());
        foreach (var (group, index) in groups.Select((g, i) => (g, i + 1)))
        {
            var section = format == TournamentFormat.RoundRobin ? BracketSection.RoundRobin : BracketSection.Group;
            var groupNumber = format == TournamentFormat.RoundRobin ? (int?)null : index;
            var first = matches.Where(m => m.Section == section && m.GroupNumber == groupNumber && m.Round == 1).ToList();
            var drawn = first.SelectMany(m => new[] { m.EntryAId!.Value, m.EntryBId!.Value }).ToList();
            Assert.Equal(drawn.Count, drawn.Distinct().Count());
            Assert.Equal(group.Count % 2, group.Count - drawn.Count); // one sits out when the count is odd
            Assert.All(drawn, e => Assert.Contains(e, group));
        }
    }

    private static void AssertNoImpossibleMatches(IEnumerable<TournamentMatch> matches)
    {
        var list = matches.ToList();
        foreach (var m in list)
        {
            if (m.SlotA == SlotState.Filled) Assert.NotNull(m.EntryAId);
            if (m.SlotB == SlotState.Filled) Assert.NotNull(m.EntryBId);
            if (m.EntryAId is not null && m.EntryAId == m.EntryBId) Assert.Fail("An entry cannot play itself");
            if (m.Status == MatchStatus.Ready) Assert.True(m.SlotA == SlotState.Filled && m.SlotB == SlotState.Filled, "Ready without both sides");
            if (m.Status == MatchStatus.Bye) Assert.True((m.SlotA == SlotState.Filled) ^ (m.SlotB == SlotState.Filled), "A bye needs exactly one side");
        }
        var live = list.Where(m => m.Status == MatchStatus.Ready).SelectMany(m => new[] { m.EntryAId!.Value, m.EntryBId!.Value }).ToList();
        Assert.Equal(live.Count, live.Distinct().Count());
    }

    [Fact]
    public void Double_elimination_plays_a_reset_when_the_losers_side_wins_the_grand_final()
    {
        var (entries, seeds) = Entries(2);
        var engine = new BracketEngine(TournamentFormat.DoubleElimination, new BracketOptions(BracketReset: true),
            BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.DoubleElimination, entries, new BracketOptions(BracketReset: true)), seeds, Now);
        engine.Start();
        var first = engine.Matches.Single(m => m.Section == BracketSection.Winners);
        engine.Finish(first.Id, entries[0], MatchStatus.Confirmed, 2, 1);
        var final = engine.Matches.Single(m => m.Section == BracketSection.GrandFinal && m.Round == 1);
        Assert.Equal(MatchStatus.Ready, final.Status);
        engine.Finish(final.Id, entries[1], MatchStatus.Confirmed, 0, 2);
        Assert.False(engine.IsFinished);
        var reset = engine.Matches.Single(m => m.Section == BracketSection.GrandFinal && m.Round == 2);
        Assert.Equal(MatchStatus.Ready, reset.Status);
        engine.Finish(reset.Id, entries[1], MatchStatus.Confirmed, 1, 3);
        Assert.True(engine.IsFinished);
        Assert.Equal(entries[1], engine.ChampionEntryId);
        Assert.Equal(new[] { (1, entries[1]), (2, entries[0]) }, engine.Placements());
    }

    [Fact]
    public void Without_a_reset_the_grand_final_decides_it()
    {
        var (entries, seeds) = Entries(4);
        var options = new BracketOptions(BracketReset: false);
        var engine = new BracketEngine(TournamentFormat.DoubleElimination, options, BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.DoubleElimination, entries, options), seeds, Now);
        engine.Start();
        Assert.DoesNotContain(engine.Matches, m => m.Section == BracketSection.GrandFinal && m.Round == 2);
        // Top seed wins the winners bracket, then loses the grand final.
        while (engine.Matches.FirstOrDefault(m => m.Status == MatchStatus.Ready && m.Section != BracketSection.GrandFinal) is { } m)
            engine.Finish(m.Id, seeds[m.EntryAId!.Value] < seeds[m.EntryBId!.Value] ? m.EntryAId : m.EntryBId, MatchStatus.Confirmed);
        var final = engine.Matches.Single(m => m.Section == BracketSection.GrandFinal);
        engine.Finish(final.Id, final.EntryBId, MatchStatus.Confirmed);
        Assert.True(engine.IsFinished);
        Assert.Equal(final.EntryBId, engine.ChampionEntryId);
        Assert.Equal(3, engine.Placements().Count);
    }

    [Fact]
    public void Losers_drop_into_the_losers_bracket_and_a_double_disqualification_removes_both()
    {
        var (entries, seeds) = Entries(8);
        var options = new BracketOptions();
        var engine = new BracketEngine(TournamentFormat.DoubleElimination, options, BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.DoubleElimination, entries, options), seeds, Now);
        engine.Start();
        var r1 = engine.Matches.Where(m => m.Section == BracketSection.Winners && m.Round == 1).OrderBy(m => m.Position).ToList();
        engine.Finish(r1[0].Id, r1[0].EntryAId, MatchStatus.Confirmed);
        var dropped = engine.Matches.Single(m => m.Id == r1[0].LoserNextMatchId);
        Assert.Equal(r1[0].EntryBId, dropped.EntryAId);

        engine.Finish(r1[1].Id, null, MatchStatus.DoubleDisqualified);
        Assert.Equal(2, engine.Events.OfType<EntryKnockedOut>().Count(e => e.Disqualified));
        // The losers-round-1 match now has one real side and one empty side: a bye.
        Assert.Equal(MatchStatus.Bye, dropped.Status);
        Assert.Equal(SlotState.Empty, engine.Matches.Single(m => m.Id == r1[1].NextMatchId).SlotB);
    }

    [Fact]
    public void Walkovers_and_byes_advance_without_scores()
    {
        var (entries, seeds) = Entries(3);
        var options = new BracketOptions();
        var engine = new BracketEngine(TournamentFormat.SingleElimination, options, BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.SingleElimination, entries, options), seeds, Now);
        engine.Start();
        var bye = engine.Matches.Single(m => m.Status == MatchStatus.Bye);
        Assert.Equal(entries[0], bye.WinnerEntryId);
        var ready = engine.Matches.Single(m => m.Status == MatchStatus.Ready && m.Round == 1);
        engine.Finish(ready.Id, ready.EntryBId, MatchStatus.Walkover);
        var final = engine.Matches.Single(m => m.Round == 2);
        Assert.Equal(MatchStatus.Ready, final.Status);
        Assert.Equal(entries[0], final.EntryAId);
    }

    [Fact]
    public void Seeding_is_highest_elo_first_and_ties_are_reproducible()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid(); var d = Guid.NewGuid();
        var entries = new[] { (a, 1200), (b, 1000), (c, 1000), (d, 1500) };
        var first = Seeding.Order(entries, 42);
        Assert.Equal(d, first[0]);
        Assert.Equal(a, first[1]);
        Assert.Equal(first, Seeding.Order(entries.Reverse(), 42));
        var orders = Enumerable.Range(0, 40).Select(s => string.Join(",", Seeding.Order(entries, s))).Distinct().Count();
        Assert.Equal(2, orders); // only the tie between b and c varies with the seed
    }

    [Fact]
    public void Formats_outside_the_engine_and_bad_counts_are_refused()
    {
        var two = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        Assert.Throws<BusinessRuleException>(() => BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.Swiss, two, new BracketOptions()));
        Assert.Throws<BusinessRuleException>(() => BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.SingleElimination, two.Take(1).ToList(), new BracketOptions()));
        Assert.Throws<BusinessRuleException>(() => BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.SingleElimination,
            Enumerable.Range(0, 129).Select(_ => Guid.NewGuid()).ToList(), new BracketOptions()));
    }

    [Fact]
    public void A_128_entry_bracket_is_drawn_and_a_full_round_advanced_in_under_two_seconds()
    {
        var (entries, seeds) = Entries(128);
        var clock = Stopwatch.StartNew();
        var engine = new BracketEngine(TournamentFormat.SingleElimination, new BracketOptions(),
            BracketGenerator.Generate(Guid.NewGuid(), TournamentFormat.SingleElimination, entries, new BracketOptions()), seeds, Now);
        engine.Start();
        foreach (var m in engine.Matches.Where(m => m.Round == 1).ToList())
            engine.Finish(m.Id, m.EntryAId, MatchStatus.Confirmed, 1, 0);
        clock.Stop();
        Assert.Equal(32, engine.Matches.Count(m => m.Round == 2 && m.Status == MatchStatus.Ready));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed.TotalMilliseconds:N0} ms");
    }
}
