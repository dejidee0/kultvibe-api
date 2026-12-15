using System.Collections.Concurrent;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KultVibe.Api.Tests.Security;

/// <summary>E3: nothing secret or personal reaches a log line.</summary>
public class LogScrubbingTests
{
    [Theory]
    [InlineData("Login for ada.lovelace@example.com failed", "Login for a***@example.com failed")]
    [InlineData("SMS to 2348031234567 sent", "SMS to 234803******* sent")]
    [InlineData("call +2349012345678 or 08101234567", "call +234901******* or 0810*******")]
    [InlineData("Authorization: Bearer abc.def-ghi_jkl123", "Authorization: Bearer [redacted]")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlLXZhbHVl here", "token [jwt] here")]
    [InlineData("{\"email\":\"x@y.co\",\"password\":\"hunter2!\",\"code\":\"123456\"}", "{\"email\":\"x***@y.co\",\"password\":[redacted],\"code\":[redacted]}")]
    [InlineData("password=hunter2&otp=654321", "password=[redacted]&otp=[redacted]")]
    [InlineData("StatusCode: 500 for request a21a5bf3d3c3d1985d92f268d9f04ddb", "StatusCode: 500 for request a21a5bf3d3c3d1985d92f268d9f04ddb")]
    [InlineData("Phone 234803*** masked already", "Phone 234803*** masked already")]
    public void Messages_are_scrubbed(string input, string expected) => Assert.Equal(expected, LogScrubber.Scrub(input));

    [Theory]
    [InlineData("Password", true)]
    [InlineData("NewPassword", true)]
    [InlineData("RefreshToken", true)]
    [InlineData("ClientSecret", true)]
    [InlineData("Code", true)]
    [InlineData("StatusCode", false)]
    [InlineData("UserId", false)]
    [InlineData("{OriginalFormat}", false)]
    public void Sensitive_names_are_recognised(string name, bool sensitive) => Assert.Equal(sensitive, LogScrubber.IsSensitiveName(name));

    public sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new L(this);
        public void Dispose() { }
        private sealed class L : ILogger
        {
            private readonly Capture _c;
            public L(Capture c) => _c = c;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join(" ", kv.Select(p => $"{p.Key}={p.Value}")) : string.Empty;
                _c.Lines.Enqueue(formatter(state, exception) + " | " + values);
            }
        }
    }

    [Fact]
    public void Structured_values_are_scrubbed_too()
    {
        var capture = new Capture();
        var logger = new ScrubbingLoggerProvider(capture).CreateLogger("t");
        logger.LogWarning("Sign-in {Email} with {Password} from {Phone} gave {StatusCode}", "someone@kultvibe.com", "hunter2", "2348031234567", 401);
        var line = Assert.Single(capture.Lines);
        foreach (var leak in new[] { "someone@", "hunter2", "2348031234567" }) Assert.DoesNotContain(leak, line);
        Assert.Contains("s***@kultvibe.com", line);
        Assert.Contains("401", line);
    }

    public sealed class CapturingFactory : KultVibeApiFactory
    {
        public Capture Logs { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(l => l.AddProvider(Logs));
            // The wrapper is applied to every provider registered by then, including this capture.
            builder.ConfigureTestServices(s => s.AddLogScrubbing());
        }
    }

    [Fact]
    public async Task A_real_sign_up_and_bad_login_log_nothing_sensitive()
    {
        using var f = new CapturingFactory();
        var email = AuthHelpers.NewEmail();
        var client = f.CreateHttpsClient();
        var session = await client.SignUpAsync(f, email);
        await f.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email, password = "Wrong-password-123" });
        await f.CreateHttpsClient().GetAsync("/api/auth/me?token=" + session.AccessToken);
        var all = string.Join("\n", f.Logs.Lines);
        Assert.NotEmpty(f.Logs.Lines);
        foreach (var leak in new[] { email, AuthHelpers.Password, "Wrong-password-123", session.AccessToken })
            Assert.DoesNotContain(leak, all);
    }
}
