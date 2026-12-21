using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Domain.Admin;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ValidationException = KultVibe.Domain.Exceptions.ValidationException;

namespace KultVibe.Infrastructure.Admin;

/// <summary>
/// Admin → Display: the count each public stat block must reach before the real number is shown.
/// Stored in AppSettings under "Display:Threshold:*", cached for 30 seconds and dropped on change.
/// </summary>
public sealed class DisplayThresholdsService : IDisplayThresholds
{
    public const string KeyPrefix = "Display:Threshold:";
    private const string CacheKey = "display-thresholds";

    public static readonly IReadOnlyDictionary<string, (int Default, int Min, int Max, string Label)> Blocks =
        new Dictionary<string, (int, int, int, string)>(StringComparer.Ordinal)
        {
            [StatBlocks.WaitlistCount] = (25, 0, 1_000_000, "Waitlist count"),
            [StatBlocks.TournamentEntries] = (4, 0, 128, "Tournament places taken"),
        };

    private readonly ApplicationDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;

    public DisplayThresholdsService(ApplicationDbContext db, IMemoryCache cache, IAuditTrail audit, TimeProvider time)
    {
        _db = db; _cache = cache; _audit = audit; _time = time;
    }

    public async Task<IReadOnlyDictionary<string, int>> ValuesAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(CacheKey, out IReadOnlyDictionary<string, int>? cached) && cached is not null) return cached;
        var keys = Blocks.Keys.Select(k => KeyPrefix + k).ToArray();
        var rows = await _db.AppSettings.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        IReadOnlyDictionary<string, int> values = Blocks.ToDictionary(b => b.Key,
            b => rows.TryGetValue(KeyPrefix + b.Key, out var raw) && int.TryParse(raw, out var v) && v >= b.Value.Min && v <= b.Value.Max ? v : b.Value.Default);
        _cache.Set(CacheKey, values, TimeSpan.FromSeconds(30));
        return values;
    }

    public async Task<IReadOnlyList<DisplayThresholdDto>> GetAsync(CancellationToken ct = default)
    {
        var values = await ValuesAsync(ct);
        return Blocks.Select(b => new DisplayThresholdDto
        {
            Block = b.Key, Label = b.Value.Label, Value = values[b.Key],
            Default = b.Value.Default, Min = b.Value.Min, Max = b.Value.Max,
        }).ToList();
    }

    public async Task<IReadOnlyList<DisplayThresholdDto>> UpdateAsync(SaveDisplayThresholdsRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var changes = request.Values ?? new Dictionary<string, int>();
        var errors = new List<string>();
        foreach (var (block, value) in changes)
        {
            if (!Blocks.TryGetValue(block, out var limits)) errors.Add($"Unknown stat block: {block}");
            else if (value < limits.Min || value > limits.Max) errors.Add($"{limits.Label} must be between {limits.Min:N0} and {limits.Max:N0}");
        }
        if (errors.Count > 0) throw new ValidationException(errors);
        if (changes.Count == 0) return await GetAsync(ct);

        var before = await ValuesAsync(ct);
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var (block, value) in changes)
        {
            var key = KeyPrefix + block;
            var row = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (row is null) { row = new AppSetting { Key = key }; _db.AppSettings.Add(row); }
            row.Value = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            row.UpdatedAt = now;
            row.UpdatedByUserId = actor.UserId;
        }
        _audit.Record(actor.UserId, "settings.display", "AppSetting", "Display", new { before, after = changes }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        _cache.Remove(CacheKey);
        return await GetAsync(ct);
    }
}
