using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Application.Identity;
using KultVibe.Domain.Admin;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ValidationException = KultVibe.Domain.Exceptions.ValidationException;

namespace KultVibe.Infrastructure.Admin;

/// <summary>
/// Admin → Security settings, stored in AppSettings under "Security:*". Cached for 30 seconds and
/// dropped on every admin change. Defaults apply until an admin saves a value.
/// </summary>
public sealed class SecuritySettingsService : ISecuritySettings
{
    public const string SmsDailyCapKey = "Security:SmsDailyCap";
    public const string FailedLoginKey = "Security:Alert:FailedLogins";
    public const string Unauthorized401Key = "Security:Alert:401";
    public const string Forbidden403Key = "Security:Alert:403";
    public const string TooMany429Key = "Security:Alert:429";
    public const string WindowKey = "Security:Alert:WindowMinutes";
    private const string CacheKey = "security-settings";

    public static readonly IReadOnlyDictionary<string, (int Default, int Min, int Max, string Label)> Limits = new Dictionary<string, (int, int, int, string)>
    {
        [SmsDailyCapKey] = (100, 0, 100_000, "SMS daily cap"),
        [FailedLoginKey] = (50, 5, 100_000, "Failed sign-in threshold"),
        [Unauthorized401Key] = (500, 10, 1_000_000, "401 threshold"),
        [Forbidden403Key] = (200, 10, 1_000_000, "403 threshold"),
        [TooMany429Key] = (300, 10, 1_000_000, "429 threshold"),
        [WindowKey] = (10, 1, 1440, "Alert window"),
    };

    private readonly ApplicationDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IAuditTrail _audit;
    private readonly TimeProvider _time;

    public SecuritySettingsService(ApplicationDbContext db, IMemoryCache cache, IAuditTrail audit, TimeProvider time)
    {
        _db = db; _cache = cache; _audit = audit; _time = time;
    }

    public async Task<IReadOnlyDictionary<string, int>> ValuesAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(CacheKey, out IReadOnlyDictionary<string, int>? cached) && cached is not null) return cached;
        var keys = Limits.Keys.ToArray();
        var rows = await _db.AppSettings.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        var values = Limits.ToDictionary(l => l.Key, l => rows.TryGetValue(l.Key, out var raw) && int.TryParse(raw, out var v) && v >= l.Value.Min && v <= l.Value.Max ? v : l.Value.Default);
        _cache.Set(CacheKey, (IReadOnlyDictionary<string, int>)values, TimeSpan.FromSeconds(30));
        return values;
    }

    public async Task<SecuritySettingsDto> GetAsync(CancellationToken ct = default)
    {
        var v = await ValuesAsync(ct);
        return new SecuritySettingsDto
        {
            SmsDailyCap = v[SmsDailyCapKey],
            SmsSentToday = await SmsBudget.SentTodayAsync(_db, _time, ct),
            FailedLoginThreshold = v[FailedLoginKey],
            Unauthorized401Threshold = v[Unauthorized401Key],
            Forbidden403Threshold = v[Forbidden403Key],
            TooMany429Threshold = v[TooMany429Key],
            WindowMinutes = v[WindowKey],
        };
    }

    public async Task<SecuritySettingsDto> UpdateAsync(UpdateSecuritySettingsRequest request, AdminActor actor, CancellationToken ct = default)
    {
        var changes = new Dictionary<string, int?>
        {
            [SmsDailyCapKey] = request.SmsDailyCap,
            [FailedLoginKey] = request.FailedLoginThreshold,
            [Unauthorized401Key] = request.Unauthorized401Threshold,
            [Forbidden403Key] = request.Forbidden403Threshold,
            [TooMany429Key] = request.TooMany429Threshold,
            [WindowKey] = request.WindowMinutes,
        }.Where(c => c.Value is not null).ToDictionary(c => c.Key, c => c.Value!.Value);

        var errors = changes.Where(c => c.Value < Limits[c.Key].Min || c.Value > Limits[c.Key].Max)
            .Select(c => $"{Limits[c.Key].Label} must be between {Limits[c.Key].Min:N0} and {Limits[c.Key].Max:N0}").ToList();
        if (errors.Count > 0) throw new ValidationException(errors);

        var before = await GetAsync(ct);
        foreach (var (key, value) in changes)
        {
            var row = await _db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (row is null) { row = new AppSetting { Key = key }; _db.AppSettings.Add(row); }
            row.Value = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            row.UpdatedAt = _time.GetUtcNow().UtcDateTime;
            row.UpdatedByUserId = actor.UserId;
        }
        _audit.Record(actor.UserId, "settings.security", "AppSetting", "Security", new { before, request }, actor.Ip);
        await _db.SaveChangesAsync(ct);
        _cache.Remove(CacheKey);
        return await GetAsync(ct);
    }
}

/// <summary>
/// The platform-wide daily SMS budget, counted from today's (UTC) phone codes in the database so it
/// holds across restarts and instances. When it is reached, SMS stops until midnight UTC and every
/// admin is emailed once.
/// </summary>
public sealed class SmsBudget : ISmsBudget
{
    private readonly ApplicationDbContext _db;
    private readonly SecuritySettingsService _settings;
    private readonly ISecurityAlerts _alerts;
    private readonly TimeProvider _time;

    public SmsBudget(ApplicationDbContext db, SecuritySettingsService settings, ISecurityAlerts alerts, TimeProvider time)
    {
        _db = db; _settings = settings; _alerts = alerts; _time = time;
    }

    internal static Task<int> SentTodayAsync(ApplicationDbContext db, TimeProvider time, CancellationToken ct)
    {
        var today = time.GetUtcNow().UtcDateTime.Date;
        return db.OtpCodes.AsNoTracking().CountAsync(o => o.Purpose == OtpPurpose.VerifyPhone && o.CreatedAt >= today, ct);
    }

    public async Task<bool> TryUseAsync(CancellationToken ct = default)
    {
        var cap = (await _settings.ValuesAsync(ct))[SecuritySettingsService.SmsDailyCapKey];
        var sent = await SentTodayAsync(_db, _time, ct);
        if (sent < cap) return true;
        await _alerts.RaiseAsync(ISecurityAlerts.OtpCapReached, "SMS daily cap reached",
            $"{sent:N0} SMS codes were sent today, which reaches the daily cap of {cap:N0}. Phone verification is paused until midnight UTC. " +
            "Raise the cap in Admin → Security if this is real demand.", _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd"), ct);
        return false;
    }
}

/// <summary>Emails every admin (Brevo) and writes an audit row. Same kind and key: at most once an hour.</summary>
public sealed class SecurityAlerts : ISecurityAlerts
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IAttemptThrottle _throttle;
    private readonly ILogger<SecurityAlerts> _logger;

    public SecurityAlerts(IServiceScopeFactory scopes, IAttemptThrottle throttle, ILogger<SecurityAlerts> logger)
    {
        _scopes = scopes; _throttle = throttle; _logger = logger;
    }

    public async Task RaiseAsync(string kind, string subject, string detail, string? dedupeKey = null, CancellationToken ct = default)
    {
        if (!_throttle.TryRecord($"security-alert:{kind}:{dedupeKey}", 1, TimeSpan.FromHours(1))) return;
        _logger.LogWarning("Security alert {Kind}: {Subject}", kind, subject);
        try
        {
            // A separate scope so the alert never saves (or is lost with) the caller's unit of work.
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditTrail>();
            audit.Record(null, $"security.alert.{kind}", "Security", dedupeKey, new { subject, detail });
            await db.SaveChangesAsync(ct);

            var email = scope.ServiceProvider.GetRequiredService<INotificationEmailSender>();
            var admins = await db.Users.AsNoTracking()
                .Where(u => u.DeletedAt == null && u.Roles.Any(r => r.Role == Role.Admin))
                .Select(u => new { u.Email, u.Handle }).ToListAsync(ct);
            foreach (var admin in admins)
                await email.SendAsync(admin.Email, admin.Handle, $"[KultVibe security] {subject}", subject, detail, "/dashboard/admin", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not deliver security alert {Kind}", kind);
        }
    }
}
