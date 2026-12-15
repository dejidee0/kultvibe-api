using System.Reflection;
using Sentry;
using Sentry.AspNetCore;

namespace KultVibe.API.Security;

/// <summary>
/// F1: error reporting to Sentry. Off unless <c>Sentry:Dsn</c> is set (host config only, never committed).
/// No default PII, no request bodies, no cookies; every message, exception value, header, query string and
/// breadcrumb goes through <see cref="LogScrubber"/> before it leaves the process.
/// </summary>
public static class SentrySetup
{
    public static bool IsEnabled(IConfiguration config) => !string.IsNullOrWhiteSpace(config["Sentry:Dsn"]);

    /// <summary>Release name: Sentry:Release when set, otherwise the API assembly's informational version.</summary>
    public static string ReleaseName(IConfiguration config)
    {
        var configured = config["Sentry:Release"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var version = typeof(SentrySetup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? typeof(SentrySetup).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        return "kultvibe-api@" + version;
    }

    public static WebApplicationBuilder AddSentryMonitoring(this WebApplicationBuilder builder)
    {
        if (!IsEnabled(builder.Configuration)) return builder;
        var config = builder.Configuration;
        builder.WebHost.UseSentry(o => Configure(o, config, builder.Environment.EnvironmentName));
        return builder;
    }

    public static void Configure(SentryAspNetCoreOptions o, IConfiguration config, string environment)
    {
        o.Dsn = config["Sentry:Dsn"];
        o.Environment = environment;
        o.Release = ReleaseName(config);
        o.SendDefaultPii = false;
        o.MaxRequestBodySize = Sentry.Extensibility.RequestSize.None;
        o.TracesSampleRate = double.TryParse(config["Sentry:TracesSampleRate"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rate) ? Math.Clamp(rate, 0, 1) : 0;
        o.SetBeforeSend((e, _) => Scrub(e));
        o.SetBeforeBreadcrumb((b, _) => ScrubBreadcrumb(b));
    }

    private static readonly string[] DroppedHeaders = { "Authorization", "Cookie", "Set-Cookie", "X-KV-Client", "cf-turnstile-response", "X-Turnstile-Token" };

    public static SentryEvent Scrub(SentryEvent e)
    {
        e.User = new SentryUser();
        e.ServerName = null;
        if (e.Message is { } m)
        {
            m.Formatted = LogScrubber.Scrub(m.Formatted);
            m.Message = LogScrubber.Scrub(m.Message);
            m.Params = null;
        }
        if (e.SentryExceptions is { } exceptions)
            foreach (var ex in exceptions) ex.Value = LogScrubber.Scrub(ex.Value);
        var request = e.Request;
        request.Cookies = null;
        request.Data = null;
        request.QueryString = LogScrubber.Scrub(request.QueryString);
        request.Url = LogScrubber.Scrub(request.Url);
        foreach (var h in DroppedHeaders) request.Headers.Remove(h);
        foreach (var key in request.Headers.Keys.ToList()) request.Headers[key] = LogScrubber.Scrub(request.Headers[key]) ?? string.Empty;
        foreach (var key in e.Extra.Keys.ToList()) e.SetExtra(key, LogScrubber.ScrubValue(key, e.Extra[key]));
        return e;
    }

    public static Breadcrumb ScrubBreadcrumb(Breadcrumb b)
    {
        var data = b.Data?.ToDictionary(kv => kv.Key, kv => LogScrubber.ScrubValue(kv.Key, kv.Value)?.ToString() ?? string.Empty);
        return new Breadcrumb(LogScrubber.Scrub(b.Message) ?? string.Empty, b.Type ?? "default", data, b.Category, b.Level);
    }
}
