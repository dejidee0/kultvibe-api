using KultVibe.Domain.Exceptions;

namespace KultVibe.Domain.Compete;

/// <summary>Per-tournament bracket settings.</summary>
public sealed record BracketOptions(int GroupSize = 4, int GroupAdvance = 2, bool BracketReset = true)
{
    public static BracketOptions For(Tournament t) => new(t.GroupSize, t.GroupAdvance, t.BracketReset);
}

public static class BracketMath
{
    public const int MinEntries = 2;
    public const int MaxEntries = 128;

    public static int NextPowerOfTwo(int n)
    {
        var p = 1;
        while (p < n) p <<= 1;
        return p;
    }

    public static int Log2(int powerOfTwo)
    {
        var r = 0;
        while ((1 << r) < powerOfTwo) r++;
        return r;
    }

    /// <summary>
    /// Standard bracket order: seed numbers by first-round slot, so seed 1 meets the lowest seed and the
    /// top two seeds can only meet in the final. Size 8 gives 1,8,4,5,2,7,3,6.
    /// </summary>
    public static int[] SeedOrder(int size)
    {
        var order = new List<int> { 1 };
        while (order.Count < size)
        {
            var n = order.Count * 2;
            order = order.SelectMany(s => new[] { s, n + 1 - s }).ToList();
        }
        return order.ToArray();
    }
}

public static class Seeding
{
    /// <summary>
    /// Highest ELO first. Entries with equal ELO are ordered randomly using <paramref name="seed"/>, so the
    /// same seed always gives the same bracket.
    /// </summary>
    public static List<Guid> Order(IEnumerable<(Guid EntryId, int Elo)> entries, int seed)
    {
        var list = entries.OrderBy(e => e.EntryId).ToList();
        var rng = new Random(seed);
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        // OrderByDescending is stable: equal ELO keeps the shuffled order.
        return list.OrderByDescending(e => e.Elo).Select(e => e.EntryId).ToList();
    }
}

/// <summary>Builds the matches for a format from entries in seed order (index 0 = seed 1).</summary>
public static class BracketGenerator
{
    public static List<TournamentMatch> Generate(Guid tournamentId, TournamentFormat format, IReadOnlyList<Guid> seeded, BracketOptions options)
    {
        if (seeded.Count < BracketMath.MinEntries) throw new BusinessRuleException("At least 2 checked-in entries are needed to start");
        if (seeded.Count > BracketMath.MaxEntries) throw new BusinessRuleException($"A bracket holds at most {BracketMath.MaxEntries} entries");
        if (seeded.Distinct().Count() != seeded.Count) throw new BusinessRuleException("An entry can only be seeded once");
        return format switch
        {
            TournamentFormat.SingleElimination => Elimination(tournamentId, BracketMath.NextPowerOfTwo(seeded.Count), BracketSection.Winners, seeded),
            TournamentFormat.DoubleElimination => DoubleElimination(tournamentId, seeded, options.BracketReset),
            TournamentFormat.RoundRobin => RoundRobin(tournamentId, seeded, BracketSection.RoundRobin, null),
            TournamentFormat.GroupStage => GroupStage(tournamentId, seeded, options),
            _ => throw new BusinessRuleException($"{format} brackets are not supported yet"),
        };
    }

    /// <summary>Single elimination of <paramref name="size"/> slots. Without seeds, round 1 waits to be filled.</summary>
    public static List<TournamentMatch> Elimination(Guid tournamentId, int size, BracketSection section, IReadOnlyList<Guid>? seeded)
    {
        var rounds = BracketMath.Log2(size);
        var byRound = new List<TournamentMatch[]>();
        for (var r = 1; r <= rounds; r++)
            byRound.Add(Enumerable.Range(1, size >> r).Select(p => new TournamentMatch { TournamentId = tournamentId, Section = section, Round = r, Position = p }).ToArray());
        for (var r = 0; r < rounds - 1; r++)
            for (var p = 0; p < byRound[r].Length; p++)
            {
                byRound[r][p].NextMatchId = byRound[r + 1][p / 2].Id;
                byRound[r][p].NextSlot = p % 2 == 0 ? 1 : 2;
            }
        if (seeded is not null) FillFirstRound(byRound[0], seeded, size);
        return byRound.SelectMany(x => x).ToList();
    }

    /// <summary>Puts seeds into round 1 in standard order. Seeds beyond the entry count are byes (empty slots).</summary>
    public static void FillFirstRound(IReadOnlyList<TournamentMatch> firstRound, IReadOnlyList<Guid> seeded, int size)
    {
        var order = BracketMath.SeedOrder(size);
        for (var i = 0; i < firstRound.Count; i++)
        {
            Place(firstRound[i], 1, order[2 * i]);
            Place(firstRound[i], 2, order[2 * i + 1]);
        }

        void Place(TournamentMatch m, int slot, int seed)
        {
            Guid? entry = seed <= seeded.Count ? seeded[seed - 1] : null;
            var state = entry is null ? SlotState.Empty : SlotState.Filled;
            if (slot == 1) { m.EntryAId = entry; m.SlotA = state; }
            else { m.EntryBId = entry; m.SlotB = state; }
        }
    }

    public static List<TournamentMatch> DoubleElimination(Guid tournamentId, IReadOnlyList<Guid> seeded, bool bracketReset)
    {
        var size = BracketMath.NextPowerOfTwo(seeded.Count);
        var k = BracketMath.Log2(size);
        var winners = Elimination(tournamentId, size, BracketSection.Winners, seeded);
        var wb = Enumerable.Range(1, k).Select(r => winners.Where(m => m.Round == r).OrderBy(m => m.Position).ToArray()).ToArray();
        var all = new List<TournamentMatch>(winners);
        var final = new TournamentMatch { TournamentId = tournamentId, Section = BracketSection.GrandFinal, Round = 1, Position = 1 };
        all.Add(final);

        var wbFinal = wb[k - 1][0];
        wbFinal.NextMatchId = final.Id; wbFinal.NextSlot = 1;
        if (k == 1)
        {
            // Two entries: the loser of the only winners match is the losers-bracket champion.
            wbFinal.LoserNextMatchId = final.Id; wbFinal.LoserNextSlot = 2;
        }
        else
        {
            var lbRounds = 2 * (k - 1);
            var lb = new TournamentMatch[lbRounds][];
            for (var j = 1; j <= lbRounds; j++)
            {
                var count = j == 1 ? size / 4 : j % 2 == 0 ? size >> (j / 2 + 1) : size >> ((j - 1) / 2 + 2);
                lb[j - 1] = Enumerable.Range(1, count).Select(p => new TournamentMatch { TournamentId = tournamentId, Section = BracketSection.Losers, Round = j, Position = p }).ToArray();
                all.AddRange(lb[j - 1]);
            }
            // Winners round 1 losers pair up in losers round 1.
            for (var p = 0; p < wb[0].Length; p++) { wb[0][p].LoserNextMatchId = lb[0][p / 2].Id; wb[0][p].LoserNextSlot = p % 2 == 0 ? 1 : 2; }
            // Losers of winners round r (r >= 2) drop into losers round 2(r-1), alternating order to avoid quick rematches.
            for (var r = 2; r <= k; r++)
            {
                var drop = lb[2 * (r - 1) - 1];
                for (var p = 0; p < wb[r - 1].Length; p++)
                {
                    var target = r % 2 == 0 ? drop.Length - 1 - p : p;
                    wb[r - 1][p].LoserNextMatchId = drop[target].Id; wb[r - 1][p].LoserNextSlot = 2;
                }
            }
            for (var j = 1; j < lbRounds; j++)
            {
                var from = lb[j - 1];
                var to = lb[j];
                // Odd round -> even round: same position, slot A (slot B is the drop-in). Even -> odd: pairs.
                for (var p = 0; p < from.Length; p++)
                {
                    if (j % 2 == 1) { from[p].NextMatchId = to[p].Id; from[p].NextSlot = 1; }
                    else { from[p].NextMatchId = to[p / 2].Id; from[p].NextSlot = p % 2 == 0 ? 1 : 2; }
                }
            }
            var lbFinal = lb[lbRounds - 1][0];
            lbFinal.NextMatchId = final.Id; lbFinal.NextSlot = 2;
        }

        if (bracketReset)
            all.Add(new TournamentMatch { TournamentId = tournamentId, Section = BracketSection.GrandFinal, Round = 2, Position = 1 });
        return all;
    }

    /// <summary>Circle method: everyone meets everyone once. With an odd count one entry sits out each round.</summary>
    public static List<TournamentMatch> RoundRobin(Guid tournamentId, IReadOnlyList<Guid> seeded, BracketSection section, int? group)
    {
        var ring = seeded.Select(x => (Guid?)x).ToList();
        if (ring.Count % 2 == 1) ring.Add(null);
        var n = ring.Count;
        var matches = new List<TournamentMatch>();
        for (var r = 1; r < n; r++)
        {
            var position = 1;
            for (var i = 0; i < n / 2; i++)
            {
                var a = ring[i];
                var b = ring[n - 1 - i];
                if (a is null || b is null) continue;
                matches.Add(new TournamentMatch
                {
                    TournamentId = tournamentId, Section = section, GroupNumber = group, Round = r, Position = position++,
                    EntryAId = a, EntryBId = b, SlotA = SlotState.Filled, SlotB = SlotState.Filled,
                });
            }
            var last = ring[n - 1];
            ring.RemoveAt(n - 1);
            ring.Insert(1, last);
        }
        return matches;
    }

    /// <summary>Groups by snake seeding, so every group gets a similar spread of seeds.</summary>
    public static List<List<Guid>> Groups(IReadOnlyList<Guid> seeded, int groupSize)
    {
        var size = Math.Clamp(groupSize, 2, 16);
        var count = Math.Max(1, seeded.Count / size);
        var groups = Enumerable.Range(0, count).Select(_ => new List<Guid>()).ToList();
        for (var i = 0; i < seeded.Count; i++)
        {
            var row = i / count;
            var col = i % count;
            groups[row % 2 == 0 ? col : count - 1 - col].Add(seeded[i]);
        }
        return groups;
    }

    public static int Qualifiers(IReadOnlyList<List<Guid>> groups, int advance)
        => groups.Sum(g => Math.Min(Math.Max(1, advance), g.Count));

    public static List<TournamentMatch> GroupStage(Guid tournamentId, IReadOnlyList<Guid> seeded, BracketOptions options)
    {
        var groups = Groups(seeded, options.GroupSize);
        var matches = new List<TournamentMatch>();
        for (var g = 0; g < groups.Count; g++) matches.AddRange(RoundRobin(tournamentId, groups[g], BracketSection.Group, g + 1));
        var qualifiers = Qualifiers(groups, options.GroupAdvance);
        if (qualifiers >= 2) matches.AddRange(Elimination(tournamentId, BracketMath.NextPowerOfTwo(qualifiers), BracketSection.Playoff, null));
        return matches;
    }
}

public abstract record BracketEvent;
public sealed record MatchBecameReady(Guid MatchId) : BracketEvent;
public sealed record EntryKnockedOut(Guid EntryId, Guid MatchId, bool Disqualified) : BracketEvent;
/// <summary>The bracket is finished. Null when nobody won (both finalists disqualified).</summary>
public sealed record BracketFinished(Guid? ChampionEntryId) : BracketEvent;

public sealed record StandingRow(Guid EntryId, int Played, int Wins, int Losses, int ScoreFor, int ScoreAgainst)
{
    public int Difference => ScoreFor - ScoreAgainst;
}

/// <summary>
/// Moves a bracket forward: byes and empty slots resolve automatically, winners advance, losers drop
/// (double elimination) or go out, and round-robin rounds open one after another. Works on the loaded
/// matches only; the caller saves <see cref="Changed"/> and acts on <see cref="Events"/>.
/// </summary>
public sealed class BracketEngine
{
    private readonly Dictionary<Guid, TournamentMatch> _matches;
    private readonly TournamentFormat _format;
    private readonly BracketOptions _options;
    private readonly IReadOnlyDictionary<Guid, int> _seeds;
    private readonly DateTime _now;

    public BracketEngine(TournamentFormat format, BracketOptions options, IEnumerable<TournamentMatch> matches, IReadOnlyDictionary<Guid, int> seeds, DateTime now)
    {
        _format = format; _options = options; _seeds = seeds; _now = now;
        _matches = matches.ToDictionary(m => m.Id);
    }

    public List<BracketEvent> Events { get; } = new();
    public HashSet<Guid> Changed { get; } = new();
    public IReadOnlyCollection<TournamentMatch> Matches => _matches.Values;
    public bool IsFinished { get; private set; }
    public Guid? ChampionEntryId { get; private set; }
    private TournamentMatch? _decider;

    private static int SectionOrder(BracketSection s) => s switch
    {
        BracketSection.Group => 0, BracketSection.RoundRobin => 0, BracketSection.Winners => 1, BracketSection.Losers => 2,
        BracketSection.Playoff => 3, BracketSection.GrandFinal => 4, _ => 5,
    };

    private IEnumerable<TournamentMatch> Ordered => _matches.Values
        .OrderBy(m => SectionOrder(m.Section)).ThenBy(m => m.GroupNumber).ThenBy(m => m.Round).ThenBy(m => m.Position);

    /// <summary>After the draw: advance byes and open every match whose sides are known.</summary>
    public void Start()
    {
        foreach (var m in Ordered.ToList()) Resolve(m);
    }

    /// <summary>Records a decided match and moves the bracket on. A double disqualification has no winner.</summary>
    public void Finish(Guid matchId, Guid? winnerEntryId, MatchStatus status, int? scoreA = null, int? scoreB = null, bool uncontested = false)
    {
        if (!_matches.TryGetValue(matchId, out var m)) throw new NotFoundException("Match not found");
        if (m.IsFinished) throw new BusinessRuleException("This match is already decided");
        if (m.SlotA != SlotState.Filled || m.SlotB != SlotState.Filled) throw new BusinessRuleException("Both sides must be known before a result");
        if (status is not (MatchStatus.Confirmed or MatchStatus.Ruled or MatchStatus.Walkover or MatchStatus.DoubleDisqualified))
            throw new ArgumentOutOfRangeException(nameof(status), status, "Not a result status");
        if (status == MatchStatus.DoubleDisqualified)
        {
            if (winnerEntryId is not null) throw new BusinessRuleException("A double disqualification has no winner");
            m.WinnerEntryId = null; m.LoserEntryId = null;
        }
        else
        {
            if (winnerEntryId != m.EntryAId && winnerEntryId != m.EntryBId) throw new BusinessRuleException("The winner must be one of the two sides");
            m.WinnerEntryId = winnerEntryId;
            m.LoserEntryId = winnerEntryId == m.EntryAId ? m.EntryBId : m.EntryAId;
        }
        m.Status = status;
        m.ScoreA = scoreA; m.ScoreB = scoreB;
        m.Uncontested = uncontested;
        m.CompletedAt = _now;
        Changed.Add(m.Id);
        AfterFinish(m);
    }

    private void Resolve(TournamentMatch m)
    {
        if (m.Status != MatchStatus.Pending || m.SlotA == SlotState.Waiting || m.SlotB == SlotState.Waiting) return;
        if (m.Section is BracketSection.RoundRobin or BracketSection.Group)
        {
            if (RoundOpen(m)) MakeReady(m);
            return;
        }
        if (m.Section == BracketSection.GrandFinal && m.Round == 2) return; // the reset is filled only by the grand final
        var a = m.SlotA == SlotState.Filled;
        var b = m.SlotB == SlotState.Filled;
        if (a && b) { MakeReady(m); return; }
        m.CompletedAt = _now;
        Changed.Add(m.Id);
        if (a || b)
        {
            m.Status = MatchStatus.Bye;
            m.WinnerEntryId = a ? m.EntryAId : m.EntryBId;
        }
        else m.Status = MatchStatus.Void;
        AfterFinish(m);
    }

    private bool RoundOpen(TournamentMatch m)
        => m.Round == 1 || _matches.Values.Where(x => x.Section == m.Section && x.GroupNumber == m.GroupNumber && x.Round == m.Round - 1).All(x => x.IsFinished);

    private void MakeReady(TournamentMatch m)
    {
        m.Status = MatchStatus.Ready;
        m.ReadyAt = _now;
        Changed.Add(m.Id);
        Events.Add(new MatchBecameReady(m.Id));
    }

    private void AfterFinish(TournamentMatch m)
    {
        // Round robin: a double disqualification is a loss for both, not an exit.
        if (m.Section is BracketSection.RoundRobin or BracketSection.Group) { AfterRoundRobin(m); return; }
        if (m.Status == MatchStatus.DoubleDisqualified)
        {
            Out(m.EntryAId, m, true);
            Out(m.EntryBId, m, true);
        }
        if (m.Section == BracketSection.GrandFinal && m.Round == 1) { AfterGrandFinal(m); return; }

        Push(m.NextMatchId, m.NextSlot, m.WinnerEntryId);
        if (m.LoserNextMatchId is not null) Push(m.LoserNextMatchId, m.LoserNextSlot, m.Status == MatchStatus.DoubleDisqualified ? null : m.LoserEntryId);
        else if (m.Status != MatchStatus.DoubleDisqualified) Out(m.LoserEntryId, m, false);
        if (m.NextMatchId is null) Crown(m.WinnerEntryId, m);
    }

    private void AfterGrandFinal(TournamentMatch final)
    {
        var reset = _matches.Values.FirstOrDefault(x => x.Section == BracketSection.GrandFinal && x.Round == 2);
        var lowerSideWon = final.Status is MatchStatus.Confirmed or MatchStatus.Ruled or MatchStatus.Walkover
                           && final.WinnerEntryId == final.EntryBId && final.SlotA == SlotState.Filled;
        if (lowerSideWon && reset is not null)
        {
            // The winners-bracket side has its first loss: play again.
            reset.EntryAId = final.EntryAId; reset.SlotA = SlotState.Filled;
            reset.EntryBId = final.EntryBId; reset.SlotB = SlotState.Filled;
            MakeReady(reset);
            return;
        }
        if (reset is not null && reset.Status == MatchStatus.Pending)
        {
            reset.Status = MatchStatus.Void;
            reset.CompletedAt = _now;
            Changed.Add(reset.Id);
        }
        if (final.Status != MatchStatus.DoubleDisqualified) Out(final.LoserEntryId, final, false);
        Crown(final.WinnerEntryId, final);
    }

    private void AfterRoundRobin(TournamentMatch m)
    {
        var group = _matches.Values.Where(x => x.Section == m.Section && x.GroupNumber == m.GroupNumber).ToList();
        if (group.Where(x => x.Round == m.Round).All(x => x.IsFinished))
            foreach (var next in group.Where(x => x.Round == m.Round + 1).OrderBy(x => x.Position)) Resolve(next);

        if (m.Section == BracketSection.RoundRobin)
        {
            if (!group.All(x => x.IsFinished)) return;
            var table = Standings(group);
            foreach (var row in table.Skip(1)) Out(row.EntryId, m, false);
            Crown(table.Count > 0 ? table[0].EntryId : null, m);
            return;
        }

        if (_matches.Values.Where(x => x.Section == BracketSection.Group).All(x => x.IsFinished)) SeedPlayoff(m);
    }

    private void SeedPlayoff(TournamentMatch last)
    {
        var groups = _matches.Values.Where(x => x.Section == BracketSection.Group).GroupBy(x => x.GroupNumber ?? 0).OrderBy(g => g.Key)
            .Select(g => Standings(g.ToList())).ToList();
        var advance = Math.Max(1, _options.GroupAdvance);
        var qualifiers = new List<Guid>();
        for (var place = 0; place < advance; place++)
        {
            var order = place % 2 == 0 ? groups : Enumerable.Reverse(groups).ToList();
            foreach (var table in order)
                if (place < table.Count) qualifiers.Add(table[place].EntryId);
        }
        foreach (var table in groups)
            foreach (var row in table.Skip(advance)) Out(row.EntryId, last, false);

        var firstRound = _matches.Values.Where(x => x.Section == BracketSection.Playoff && x.Round == 1).OrderBy(x => x.Position).ToList();
        if (firstRound.Count == 0)
        {
            Crown(qualifiers.FirstOrDefault() is var c && c != Guid.Empty ? c : null, last);
            return;
        }
        BracketGenerator.FillFirstRound(firstRound, qualifiers, firstRound.Count * 2);
        foreach (var m in firstRound) { Changed.Add(m.Id); Resolve(m); }
    }

    private void Push(Guid? targetId, int? slot, Guid? entry)
    {
        if (targetId is null || !_matches.TryGetValue(targetId.Value, out var t)) return;
        var state = entry is null ? SlotState.Empty : SlotState.Filled;
        if (slot == 1) { t.EntryAId = entry; t.SlotA = state; }
        else { t.EntryBId = entry; t.SlotB = state; }
        Changed.Add(t.Id);
        Resolve(t);
    }

    private void Out(Guid? entryId, TournamentMatch m, bool disqualified)
    {
        if (entryId is not null) Events.Add(new EntryKnockedOut(entryId.Value, m.Id, disqualified));
    }

    private void Crown(Guid? entryId, TournamentMatch decider)
    {
        if (IsFinished) return;
        IsFinished = true;
        ChampionEntryId = entryId;
        _decider = decider;
        Events.Add(new BracketFinished(entryId));
    }

    /// <summary>Wins, then score difference, then points scored, then seed.</summary>
    public List<StandingRow> Standings(IReadOnlyCollection<TournamentMatch> matches)
    {
        var rows = new Dictionary<Guid, (int P, int W, int L, int F, int A)>();
        void Touch(Guid? e) { if (e is { } id && !rows.ContainsKey(id)) rows[id] = (0, 0, 0, 0, 0); }
        foreach (var m in matches) { Touch(m.EntryAId); Touch(m.EntryBId); }
        foreach (var m in matches.Where(x => x.IsFinished && x.EntryAId is not null && x.EntryBId is not null && x.Status is not (MatchStatus.Void or MatchStatus.Bye)))
        {
            var a = rows[m.EntryAId!.Value];
            var b = rows[m.EntryBId!.Value];
            a.P++; b.P++;
            if (m.WinnerEntryId == m.EntryAId) { a.W++; b.L++; }
            else if (m.WinnerEntryId == m.EntryBId) { b.W++; a.L++; }
            else { a.L++; b.L++; }
            if (m.ScoreA is { } sa && m.ScoreB is { } sb) { a.F += sa; a.A += sb; b.F += sb; b.A += sa; }
            rows[m.EntryAId.Value] = a;
            rows[m.EntryBId.Value] = b;
        }
        return rows.Select(r => new StandingRow(r.Key, r.Value.P, r.Value.W, r.Value.L, r.Value.F, r.Value.A))
            .OrderByDescending(r => r.Wins).ThenByDescending(r => r.Difference).ThenByDescending(r => r.ScoreFor)
            .ThenBy(r => _seeds.TryGetValue(r.EntryId, out var s) ? s : int.MaxValue).ThenBy(r => r.EntryId)
            .ToList();
    }

    /// <summary>1st, 2nd and (where the format decides one) 3rd, once the bracket is finished.</summary>
    public List<(int Place, Guid EntryId)> Placements()
    {
        var places = new List<(int, Guid)>();
        if (!IsFinished || ChampionEntryId is null) return places;
        places.Add((1, ChampionEntryId.Value));
        if (_format == TournamentFormat.RoundRobin)
        {
            var table = Standings(_matches.Values.Where(x => x.Section == BracketSection.RoundRobin).ToList());
            if (table.Count > 1) places.Add((2, table[1].EntryId));
            if (table.Count > 2) places.Add((3, table[2].EntryId));
            return places;
        }
        if (_decider?.LoserEntryId is { } second) places.Add((2, second));
        if (_format == TournamentFormat.DoubleElimination)
        {
            var lbFinal = _matches.Values.Where(x => x.Section == BracketSection.Losers).OrderByDescending(x => x.Round).FirstOrDefault();
            var third = lbFinal?.LoserEntryId;
            if (lbFinal is null)
            {
                // Two-entry double elimination has no losers bracket and no third place.
            }
            else if (third is not null && places.All(p => p.Item2 != third)) places.Add((3, third.Value));
        }
        return places;
    }
}
