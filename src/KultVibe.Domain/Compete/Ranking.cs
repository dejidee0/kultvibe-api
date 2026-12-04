namespace KultVibe.Domain.Compete;

/// <summary>
/// ELO maths (TDD section 7). Every player starts at 1000. K is 32 below 2100 and 16 from 2100,
/// chosen per player from that player's rating before the match. Results are whole points.
/// </summary>
public static class Elo
{
    public const int StartingRating = 1000;
    public const int HighRatingThreshold = 2100;
    public const int KLow = 32;
    public const int KHigh = 16;

    public static int KFactor(int rating) => rating >= HighRatingThreshold ? KHigh : KLow;

    /// <summary>Expected score of a player rated <paramref name="rating"/> against <paramref name="opponent"/>.</summary>
    public static double Expected(int rating, int opponent) => 1.0 / (1.0 + Math.Pow(10, (opponent - rating) / 400.0));

    /// <summary>Rating change for one player. <paramref name="score"/> is 1 for a win, 0 for a loss.</summary>
    public static int Delta(int rating, int opponent, double score)
        => (int)Math.Round(KFactor(rating) * (score - Expected(rating, opponent)), MidpointRounding.AwayFromZero);

    /// <summary>Both changes for a decided match.</summary>
    public static (int WinnerDelta, int LoserDelta) Apply(int winnerRating, int loserRating)
        => (Delta(winnerRating, loserRating, 1), Delta(loserRating, winnerRating, 0));
}

/// <summary>A rank tier and the lowest ELO that reaches it (SRS decision D2).</summary>
public class RankThreshold
{
    /// <summary>Stable key, for example "IronFang".</summary>
    public string Tier { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int MinElo { get; set; }
    public int SortOrder { get; set; }

    /// <summary>The D2 ladder; also the seed data for the RankThresholds table.</summary>
    public static readonly RankThreshold[] Defaults =
    {
        new() { Tier = "Gravel", Label = "Gravel", MinElo = 0, SortOrder = 1 },
        new() { Tier = "CopperShield", Label = "Copper Shield", MinElo = 1100, SortOrder = 2 },
        new() { Tier = "IronFang", Label = "Iron Fang", MinElo = 1250, SortOrder = 3 },
        new() { Tier = "Savanna", Label = "Savanna", MinElo = 1400, SortOrder = 4 },
        new() { Tier = "Lion", Label = "Lion", MinElo = 1550, SortOrder = 5 },
        new() { Tier = "Obsidian", Label = "Obsidian", MinElo = 1750, SortOrder = 6 },
        new() { Tier = "DiamondFang", Label = "Diamond Fang", MinElo = 1950, SortOrder = 7 },
        new() { Tier = "ArenaKing", Label = "Arena King", MinElo = 2100, SortOrder = 8 },
    };
}

public static class RankTiers
{
    /// <summary>The highest tier whose floor the rating reaches.</summary>
    public static RankThreshold For(int elo, IReadOnlyCollection<RankThreshold> thresholds)
    {
        var ordered = thresholds.OrderBy(t => t.MinElo).ToArray();
        if (ordered.Length == 0) throw new InvalidOperationException("No rank thresholds configured");
        var tier = ordered[0];
        foreach (var t in ordered) if (elo >= t.MinElo) tier = t;
        return tier;
    }

    /// <summary>The next tier up, or null at the top.</summary>
    public static RankThreshold? Next(int elo, IReadOnlyCollection<RankThreshold> thresholds)
        => thresholds.OrderBy(t => t.MinElo).FirstOrDefault(t => t.MinElo > elo);

    /// <summary>Overall rank: the highest tier across every game the player has a rating in.</summary>
    public static RankThreshold Overall(IEnumerable<int> ratings, IReadOnlyCollection<RankThreshold> thresholds)
    {
        var list = ratings.ToArray();
        return For(list.Length == 0 ? Elo.StartingRating : list.Max(), thresholds);
    }
}

/// <summary>
/// Daily-play streaks from recorded matches only. Days are Lagos calendar days (WAT, UTC+1).
/// The current streak counts back from today, or from yesterday if nothing is recorded today yet.
/// </summary>
public static class Streaks
{
    public static readonly TimeSpan LagosOffset = TimeSpan.FromHours(1);

    public static DateOnly LagosDay(DateTime utc) => DateOnly.FromDateTime(utc + LagosOffset);

    public static (int Current, int Longest) Compute(IEnumerable<DateOnly> playedDays, DateOnly today)
    {
        var days = playedDays.Distinct().OrderBy(d => d).ToArray();
        if (days.Length == 0) return (0, 0);

        int longest = 1, run = 1;
        for (var i = 1; i < days.Length; i++)
        {
            run = days[i].DayNumber - days[i - 1].DayNumber == 1 ? run + 1 : 1;
            longest = Math.Max(longest, run);
        }

        var last = days[^1];
        var gap = today.DayNumber - last.DayNumber;
        if (gap > 1 || gap < 0) return (0, longest);

        var current = 1;
        for (var i = days.Length - 1; i > 0 && days[i].DayNumber - days[i - 1].DayNumber == 1; i--) current++;
        return (current, longest);
    }
}
