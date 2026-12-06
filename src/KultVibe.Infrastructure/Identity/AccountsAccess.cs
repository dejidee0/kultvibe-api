using KultVibe.Application.Common;
using KultVibe.Application.Identity;
using KultVibe.Domain.Admin;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ValidationException = KultVibe.Domain.Exceptions.ValidationException;

namespace KultVibe.Infrastructure.Identity;

/// <summary>
/// Accounts mode and the Preview allow-list. The admin's values (AppSettings) win over configuration,
/// so switching Preview to Open is one admin action with no redeploy. Cached for 30 seconds per instance
/// and dropped on every admin change.
/// </summary>
public sealed class AccountsAccess : IAccountsAccess
{
    public const string ModeKey = "Accounts:Mode";
    public const string AllowListKey = "Accounts:PreviewAllowList";
    private const string CacheKey = "accounts-access";
    private const int MaxValueLength = 1000;
    private static readonly char[] Separators = { ',', ';', ' ', '\n', '\r', '\t' };

    private readonly ApplicationDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly AccountFeatures _features;
    private readonly AccountsOptions _options;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;
    private readonly JwtKeyMaterial _keys;

    public AccountsAccess(ApplicationDbContext db, IMemoryCache cache, IOptions<AccountFeatures> features, IOptions<AccountsOptions> options, IAuditTrail audit, TimeProvider time, JwtKeyMaterial keys)
    {
        _db = db; _cache = cache; _features = features.Value; _options = options.Value; _audit = audit; _time = time; _keys = keys;
    }

    private sealed record Snapshot(AccountsMode Mode, bool ModeFromAdmin, HashSet<string> AllowList);

    public async Task<AccountsMode> GetModeAsync(CancellationToken ct = default) => (await LoadAsync(ct)).Mode;

    public async Task<bool> IsAllowedAsync(string email, CancellationToken ct = default)
    {
        var s = await LoadAsync(ct);
        if (s.Mode == AccountsMode.Open) return true;
        if (s.Mode == AccountsMode.Closed) return false;
        var normalized = Normalize(email);
        if (s.AllowList.Contains(normalized)) return true;
        // Admins can always sign in to run the preview.
        return await _db.Users.AsNoTracking().AnyAsync(u => u.Email == normalized && u.DeletedAt == null && u.Roles.Any(r => r.Role == Role.Admin), ct);
    }

    public async Task<AccountsSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var s = await LoadAsync(ct);
        return new AccountsSettingsDto { Mode = s.Mode.ToString(), ModeSource = s.ModeFromAdmin ? "admin" : "config", PreviewAllowList = s.AllowList.Order(StringComparer.Ordinal).ToArray() };
    }

    public async Task<AccountsSettingsDto> UpdateSettingsAsync(UpdateAccountsSettingsRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var before = await GetSettingsAsync(ct);
        if (request.Mode is not null)
        {
            if (!Enum.TryParse<AccountsMode>(request.Mode, true, out var mode) || !Enum.IsDefined(mode) || int.TryParse(request.Mode, out _))
                throw new ValidationException("Mode must be Closed, Preview or Open");
            if (mode != AccountsMode.Closed && _keys.IsEphemeral)
                throw new ValidationException("Set Jwt:Secret on the server before opening accounts");
            await UpsertAsync(ModeKey, mode.ToString(), actor, ct);
        }
        if (request.PreviewAllowList is not null)
        {
            var emails = request.PreviewAllowList.SelectMany(e => (e ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
                .Select(Normalize).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var invalid = emails.Where(e => !LooksLikeEmail(e)).ToArray();
            if (invalid.Length > 0) throw new ValidationException($"Not an email address: {string.Join(", ", invalid.Take(3))}");
            var value = string.Join(",", emails);
            if (value.Length > MaxValueLength) throw new ValidationException("The preview list is full (1,000 characters). Remove someone first.");
            await UpsertAsync(AllowListKey, value, actor, ct);
        }
        _audit.Record(actor.UserId, "settings.accounts", "AppSetting", "Accounts", new { before, request }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        _cache.Remove(CacheKey);
        return await GetSettingsAsync(ct);
    }

    private async Task UpsertAsync(string key, string value, AdminActor actor, CancellationToken ct)
    {
        var row = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row is null) { row = new AppSetting { Key = key }; _db.AppSettings.Add(row); }
        row.Value = value;
        row.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        row.UpdatedByUserId = actor.UserId;
    }

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CacheKey, out Snapshot? cached) && cached is not null) return cached;
        var rows = await _db.AppSettings.AsNoTracking().Where(s => s.Key == ModeKey || s.Key == AllowListKey).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var fromAdmin = rows.TryGetValue(ModeKey, out var m) && Enum.TryParse<AccountsMode>(m, true, out var adminMode) && Enum.IsDefined(adminMode);
        var mode = fromAdmin ? Enum.Parse<AccountsMode>(m!, true) : _features.ConfiguredMode;
        var list = rows.TryGetValue(AllowListKey, out var l) ? l : _options.PreviewAllowList;
        var snapshot = new Snapshot(mode, fromAdmin, Parse(list));
        _cache.Set(CacheKey, snapshot, TimeSpan.FromSeconds(30));
        return snapshot;
    }

    private static HashSet<string> Parse(string? list)
        => (list ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).Where(LooksLikeEmail).ToHashSet(StringComparer.Ordinal);

    private static string Normalize(string email) => email.Trim().ToLowerInvariant();
    private static bool LooksLikeEmail(string e) => e.Length is > 3 and <= 254 && e.IndexOf('@') > 0 && e.IndexOf('@') == e.LastIndexOf('@') && e.LastIndexOf('.') > e.IndexOf('@');
}
