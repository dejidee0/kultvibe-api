using System.Net;

namespace KultVibe.API.Security;

/// <summary>Bound from "Cloudflare". Ranges are Cloudflare's published edge ranges (cloudflare.com/ips).</summary>
public sealed class CloudflareOptions
{
    public const string SectionName = "Cloudflare";

    /// <summary>Overrides the built-in list when set. The weekly refresh replaces both in memory.</summary>
    public string[] IpRanges { get; set; } = Array.Empty<string>();
    public string RefreshUrlV4 { get; set; } = "https://www.cloudflare.com/ips-v4";
    public string RefreshUrlV6 { get; set; } = "https://www.cloudflare.com/ips-v6";
    public int RefreshDays { get; set; } = 7;

    public static readonly string[] BuiltIn =
    {
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18",
        "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17",
        "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32",
        "2a06:98c0::/29", "2c0f:f248::/32",
    };
}

/// <summary>The current Cloudflare edge ranges. Swapped atomically by the refresh job.</summary>
public sealed class CloudflareIpRanges
{
    private volatile IReadOnlyList<IPNetwork> _ranges;

    public CloudflareIpRanges(Microsoft.Extensions.Options.IOptions<CloudflareOptions> options)
    {
        var configured = options.Value.IpRanges.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray();
        _ranges = Parse(configured.Length > 0 ? configured : CloudflareOptions.BuiltIn);
    }

    public int Count => _ranges.Count;
    public DateTime? RefreshedAt { get; private set; }

    public bool Contains(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var range in _ranges) if (range.Contains(address)) return true;
        return false;
    }

    public void Replace(IEnumerable<string> cidrs, DateTime at)
    {
        _ranges = Parse(cidrs);
        RefreshedAt = at;
    }

    public static IReadOnlyList<IPNetwork> Parse(IEnumerable<string> cidrs)
        => cidrs.Select(c => c.Trim()).Where(c => c.Length > 0).Select(c => IPNetwork.Parse(c)).ToArray();
}

/// <summary>
/// B5. When the peer is a Cloudflare edge, the client's address comes from CF-Connecting-IP (so per-IP
/// limits and logs see the real visitor). With Features:CloudflareOnly on, any other peer gets 403:
/// the origin answers only through Cloudflare. /.well-known is handled before this runs.
/// </summary>
public sealed class CloudflareOriginLockMiddleware
{
    public const string ConnectingIpHeader = "CF-Connecting-IP";
    private readonly RequestDelegate _next;
    private readonly CloudflareIpRanges _ranges;
    private readonly bool _enforce;
    private readonly ILogger<CloudflareOriginLockMiddleware> _logger;

    public CloudflareOriginLockMiddleware(RequestDelegate next, CloudflareIpRanges ranges, IConfiguration configuration, ILogger<CloudflareOriginLockMiddleware> logger)
    {
        _next = next; _ranges = ranges; _logger = logger;
        _enforce = configuration.GetValue<bool>("Features:CloudflareOnly");
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (_ranges.Contains(peer))
        {
            if (IPAddress.TryParse(context.Request.Headers[ConnectingIpHeader].ToString(), out var client))
                context.Connection.RemoteIpAddress = client;
        }
        else if (_enforce)
        {
            _logger.LogWarning("Blocked a request that did not come through Cloudflare");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await _next(context);
    }
}

/// <summary>Refreshes the ranges at start-up and then weekly (only while the lock is on). Keeps the old list on any error.</summary>
public sealed class CloudflareRangesRefresher : BackgroundService
{
    private readonly IHttpClientFactory _http;
    private readonly CloudflareIpRanges _ranges;
    private readonly CloudflareOptions _options;
    private readonly bool _enabled;
    private readonly TimeProvider _time;
    private readonly ILogger<CloudflareRangesRefresher> _logger;

    public CloudflareRangesRefresher(IHttpClientFactory http, CloudflareIpRanges ranges, Microsoft.Extensions.Options.IOptions<CloudflareOptions> options,
        IConfiguration configuration, TimeProvider time, ILogger<CloudflareRangesRefresher> logger)
    {
        _http = http; _ranges = ranges; _options = options.Value; _time = time; _logger = logger;
        _enabled = configuration.GetValue<bool>("Features:CloudflareOnly");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshOnceAsync(stoppingToken);
            try { await Task.Delay(TimeSpan.FromDays(Math.Max(1, _options.RefreshDays)), _time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<bool> RefreshOnceAsync(CancellationToken ct)
    {
        try
        {
            var client = _http.CreateClient(nameof(CloudflareRangesRefresher));
            var lines = new List<string>();
            foreach (var url in new[] { _options.RefreshUrlV4, _options.RefreshUrlV6 })
                lines.AddRange((await client.GetStringAsync(url, ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var parsed = CloudflareIpRanges.Parse(lines);
            // Sanity check: a truncated or hijacked answer must not lock everyone out.
            if (parsed.Count(n => n.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) < 5)
                throw new InvalidOperationException("Too few IPv4 ranges in the response");
            _ranges.Replace(lines, _time.GetUtcNow().UtcDateTime);
            _logger.LogInformation("Cloudflare ranges refreshed: {Count} ranges", parsed.Count);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cloudflare range refresh failed; keeping the current {Count} ranges", _ranges.Count);
            return false;
        }
    }
}

public static class CloudflareOriginLockExtensions
{
    public static WebApplicationBuilder AddCloudflareOriginLock(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<CloudflareOptions>(builder.Configuration.GetSection(CloudflareOptions.SectionName));
        builder.Services.AddSingleton<CloudflareIpRanges>();
        builder.Services.AddHttpClient(nameof(CloudflareRangesRefresher), c => c.Timeout = TimeSpan.FromSeconds(15));
        builder.Services.AddHostedService<CloudflareRangesRefresher>();
        return builder;
    }

    public static IApplicationBuilder UseCloudflareOriginLock(this IApplicationBuilder app) => app.UseMiddleware<CloudflareOriginLockMiddleware>();
}
