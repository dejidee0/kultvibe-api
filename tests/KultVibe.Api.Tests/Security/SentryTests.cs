using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sentry;
using Sentry.AspNetCore;
using Sentry.Protocol;

namespace KultVibe.Api.Tests.Security;

/// <summary>F1: Sentry is off without a DSN, and nothing personal leaves in an event.</summary>
public class SentryTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Disabled_without_a_dsn()
    {
        Assert.False(SentrySetup.IsEnabled(Config()));
        Assert.False(SentrySetup.IsEnabled(Config(("Sentry:Dsn", " "))));
        using var f = new KultVibeApiFactory();
        _ = f.CreateHttpsClient();
        Assert.Null(f.Services.GetService<Microsoft.Extensions.Options.IOptions<SentryAspNetCoreOptions>>()?.Value.Dsn);
    }

    [Fact]
    public void Options_send_no_pii_and_carry_a_release()
    {
        var o = new SentryAspNetCoreOptions();
        SentrySetup.Configure(o, Config(("Sentry:Dsn", "https://key@o0.ingest.sentry.io/1"), ("Sentry:Release", "kultvibe-api@abc123")), "Production");
        Assert.False(o.SendDefaultPii);
        Assert.Equal("kultvibe-api@abc123", o.Release);
        Assert.Equal("Production", o.Environment);
        Assert.Equal(Sentry.Extensibility.RequestSize.None, o.MaxRequestBodySize);
        Assert.Equal(0, o.TracesSampleRate);
        Assert.StartsWith("kultvibe-api@", SentrySetup.ReleaseName(Config()));
    }

    [Fact]
    public void Events_are_scrubbed_before_sending()
    {
        var e = new SentryEvent(new InvalidOperationException("Reset failed for ada@example.com with token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlLXZhbHVl"))
        {
            Message = new SentryMessage { Formatted = "SMS to 2348031234567 password=hunter2" },
            User = new SentryUser { Email = "ada@example.com", IpAddress = "1.2.3.4" },
        };
        e.Request.Cookies = "__Host-kv_refresh=secret";
        e.Request.Headers["Authorization"] = "Bearer abc";
        e.Request.Headers["User-Agent"] = "test";
        e.Request.QueryString = "?email=ada@example.com&code=123456";
        e.SetExtra("Password", "hunter2");
        e.SentryExceptions = new[] { new SentryException { Value = "Reset failed for ada@example.com" } };

        var s = SentrySetup.Scrub(e);
        var text = string.Join("|", s.Message!.Formatted, s.Request.QueryString, s.Request.Cookies, string.Join(",", s.Request.Headers.Values),
            string.Join(",", s.SentryExceptions!.Select(x => x.Value)), string.Join(",", s.Extra.Values), s.User.Email, s.User.IpAddress);
        foreach (var leak in new[] { "ada@", "eyJhbGci", "2348031234567", "hunter2", "secret", "Bearer abc", "123456", "1.2.3.4" })
            Assert.DoesNotContain(leak, text);
        Assert.Equal("test", s.Request.Headers["User-Agent"]);
        Assert.False(s.Request.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public void Breadcrumbs_are_scrubbed()
    {
        var b = SentrySetup.ScrubBreadcrumb(new Breadcrumb("login ada@example.com", "default", new Dictionary<string, string> { ["token"] = "abc", ["path"] = "/api" }));
        Assert.Equal("login a***@example.com", b.Message);
        Assert.Equal("[redacted]", b.Data!["token"]);
        Assert.Equal("/api", b.Data["path"]);
    }
}
