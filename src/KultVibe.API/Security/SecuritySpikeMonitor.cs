using System.Collections.Concurrent;
using KultVibe.Application.Admin;
using KultVibe.Application.Common;

namespace KultVibe.API.Security;

/// <summary>
/// F2: counts failed sign-ins and 401 / 403 / 429 responses in a sliding window and emails admins when a count
/// reaches the threshold set in Admin → Security. <see cref="ISecurityAlerts"/> sends each kind at most once an hour.
/// </summary>
public sealed class SecuritySpikeMonitor
{
    public const string FailedLogins = "failed-logins";
    public const string Status401 = "401";
    public const string Status403 = "403";
    public const string Status429 = "429";

    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTime>> _events = new();
    private readonly TimeProvider _time;
    public SecuritySpikeMonitor(TimeProvider time) => _time = time;

    /// <summary>Records one event; true when the count inside the window has reached the threshold.</summary>
    public bool Record(string kind, int threshold, TimeSpan window, out int count)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var queue = _events.GetOrAdd(kind, _ => new ConcurrentQueue<DateTime>());
        queue.Enqueue(now);
        // Drop what fell out of the window, and never hold more than the threshold needs (memory stays bounded).
        var cap = Math.Max(threshold, 1) * 2;
        while (queue.TryPeek(out var oldest) && (oldest < now - window || queue.Count > cap)) queue.TryDequeue(out _);
        count = queue.Count;
        return threshold > 0 && count >= threshold;
    }

    public static string? KindOf(HttpContext context) => context.Response.StatusCode switch
    {
        StatusCodes.Status401Unauthorized when IsLogin(context.Request) => FailedLogins,
        StatusCodes.Status401Unauthorized => Status401,
        StatusCodes.Status403Forbidden => Status403,
        StatusCodes.Status429TooManyRequests => Status429,
        _ => null,
    };

    private static bool IsLogin(HttpRequest r) => HttpMethods.IsPost(r.Method)
        && (r.Path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) || r.Path.StartsWithSegments("/api/auth/mfa/verify", StringComparison.OrdinalIgnoreCase));

    public static int ThresholdFor(string kind, SecuritySettingsDto s) => kind switch
    {
        FailedLogins => s.FailedLoginThreshold,
        Status401 => s.Unauthorized401Threshold,
        Status403 => s.Forbidden403Threshold,
        _ => s.TooMany429Threshold,
    };

    public static string Label(string kind) => kind switch
    {
        FailedLogins => "failed sign-ins",
        Status401 => "401 Unauthorized responses",
        Status403 => "403 Forbidden responses",
        _ => "429 Too Many Requests responses",
    };
}

public sealed class SecuritySpikeMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecuritySpikeMonitor _monitor;
    private readonly ISecurityAlerts _alerts;
    private readonly ILogger<SecuritySpikeMiddleware> _logger;

    public SecuritySpikeMiddleware(RequestDelegate next, SecuritySpikeMonitor monitor, ISecurityAlerts alerts, ILogger<SecuritySpikeMiddleware> logger)
    {
        _next = next; _monitor = monitor; _alerts = alerts; _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        finally
        {
            if (SecuritySpikeMonitor.KindOf(context) is { } kind) await CountAsync(context, kind);
        }
    }

    private async Task CountAsync(HttpContext context, string kind)
    {
        try
        {
            var settings = await context.RequestServices.GetRequiredService<ISecuritySettings>().GetAsync(CancellationToken.None);
            var window = TimeSpan.FromMinutes(Math.Max(settings.WindowMinutes, 1));
            var threshold = SecuritySpikeMonitor.ThresholdFor(kind, settings);
            if (!_monitor.Record(kind, threshold, window, out var count)) return;
            var label = SecuritySpikeMonitor.Label(kind);
            // Sent in the background: the response that tipped the count is not held up by email delivery.
            _ = Task.Run(() => _alerts.RaiseAsync(ISecurityAlerts.Spike, $"Spike in {label}",
                $"{count} {label} in the last {settings.WindowMinutes} minutes (threshold {threshold}) as of {DateTime.UtcNow:u}. Check the audit log and Sentry; tighten rate limits or turn on Features:CloudflareOnly / Turnstile if it is an attack.",
                kind, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spike monitor could not count a {Kind} response", kind);
        }
    }
}
