using KultVibe.Application.Common;

namespace KultVibe.Application.Admin;

/// <summary>
/// Public stat blocks. Each shows its real number only once it reaches the admin-set threshold; below
/// it the page shows qualitative copy instead. Real figures are never inflated or rounded up.
/// </summary>
public static class StatBlocks
{
    /// <summary>"1,240+ people are already on the waitlist" (home page and share card).</summary>
    public const string WaitlistCount = "WaitlistCount";
    /// <summary>"18 of 32 places taken" on tournament cards, the featured tournament and the detail page.</summary>
    public const string TournamentEntries = "TournamentEntries";
}

/// <summary>One stat block's threshold, as Admin → Display shows it.</summary>
public sealed class DisplayThresholdDto
{
    public string Block { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public int Value { get; init; }
    public int Default { get; init; }
    public int Min { get; init; }
    public int Max { get; init; }
}

/// <summary>Block name → new threshold. Blocks left out keep their value.</summary>
public sealed class SaveDisplayThresholdsRequest
{
    public Dictionary<string, int> Values { get; init; } = new();
}

public interface IDisplayThresholds
{
    /// <summary>Every block's current threshold (cached for 30 seconds).</summary>
    Task<IReadOnlyDictionary<string, int>> ValuesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DisplayThresholdDto>> GetAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DisplayThresholdDto>> UpdateAsync(SaveDisplayThresholdsRequest request, AdminActor actor, CancellationToken ct = default);
}
