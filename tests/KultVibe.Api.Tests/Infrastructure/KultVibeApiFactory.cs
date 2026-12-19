using System.Collections.Concurrent;
using System.Net;
using KultVibe.Application.Common;
using KultVibe.Application.Identity;
using KultVibe.Application.Interfaces;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Infrastructure;

/// <summary>
/// Boots the real API pipeline against a throwaway SQL Server LocalDB database.
/// Never points at a remote database: the connection string is built here, and the
/// "Testing" environment means appsettings.Production.json and user-secrets are not loaded.
/// Each factory gets its own database (and its own rate-limiter state) and drops it on dispose.
/// Accounts are switched on; email is captured, never sent.
/// </summary>
public class KultVibeApiFactory : WebApplicationFactory<Program>
{
    public const string Environment = "Testing";
    public const string TestIpHeader = "X-Test-Client-IP";
    public const string TestJwtSecret = "test-only-secret-that-is-long-enough-0123456789";

    /// <summary>
    /// Local SQL Server. Override with KULTVIBE_TEST_SQLSERVER (e.g. a Docker container on
    /// localhost) - it must still be a local/containerised server, never a shared one.
    /// </summary>
    public static string ServerConnection =>
        System.Environment.GetEnvironmentVariable("KULTVIBE_TEST_SQLSERVER")
        ?? @"Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True;TrustServerCertificate=True";

    public string DatabaseName { get; } = $"KultVibeTests_{Guid.NewGuid():N}";

    public FakeEmailService Email { get; } = new();
    public FakeAuthEmailSender AuthEmail { get; } = new();
    public ShiftableClock Clock { get; } = new();
    public FakeSmsSender Sms { get; } = new();
    public FakeNotificationEmailSender NotificationEmail { get; } = new();
    public FakeEvidenceStore Evidence { get; } = new();

    public string ConnectionString => $"{ServerConnection};Database={DatabaseName}";

    /// <summary>Production mode for engine events (queued, delivered by the hosted service). Load tests only.</summary>
    protected virtual bool BackgroundEngineEvents => false;

    /// <summary>Extra settings for subclasses (e.g. OAuth switched on).</summary>
    protected virtual IDictionary<string, string?> Settings => new Dictionary<string, string?>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.UseSetting("CORS:AllowedOrigins", "http://localhost:3000");
        builder.UseSetting("Admin:Username", "test-admin");
        builder.UseSetting("Admin:Password", "test-password");
        builder.UseSetting("Swagger:Enabled", "false");
        builder.UseSetting("Features:AccountsOpen", "true");
        builder.UseSetting("Jwt:Secret", TestJwtSecret);
        // Key ring outside the source tree, one folder per factory.
        builder.UseSetting("DataProtection:KeysPath", Path.Combine(Path.GetTempPath(), "kultvibe-tests-keys", DatabaseName));
        // Reminders are exercised directly by a test, not by the background timer.
        builder.UseSetting("Jobs:TournamentReminders", "false");
        // The tournament clock is ticked directly by tests (TournamentClock.RunOnceAsync).
        builder.UseSetting("Jobs:TournamentClock", "false");
        // Engine notifications are delivered inline in tests so assertions see them at once.
        builder.UseSetting("Engine:BackgroundEvents", BackgroundEngineEvents ? "true" : "false");
        // Every engine format is exercised in tests, including those switched off in production.
        builder.UseSetting("Features:Formats:RoundRobin", "true");
        builder.UseSetting("Features:Formats:GroupStage", "true");
        foreach (var (key, value) in Settings) builder.UseSetting(key, value);

        builder.ConfigureServices(services =>
        {
            // Never call Brevo from tests.
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(Email);
            services.RemoveAll<IAuthEmailSender>();
            services.AddSingleton<IAuthEmailSender>(AuthEmail);
            // Never send a real SMS or notification email from tests.
            services.RemoveAll<ISmsSender>();
            services.AddSingleton<ISmsSender>(Sms);
            services.RemoveAll<INotificationEmailSender>();
            services.AddSingleton<INotificationEmailSender>(NotificationEmail);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            // Never call Cloudinary: evidence uploads are simulated.
            services.RemoveAll<KultVibe.Application.Compete.IEvidenceStore>();
            services.AddSingleton<KultVibe.Application.Compete.IEvidenceStore>(Evidence);
            // Lets each test act from its own IP so per-IP rate limits do not leak between tests.
            services.AddSingleton<IStartupFilter, TestClientIpStartupFilter>();
        });
    }

    /// <summary>An HTTPS client (so the Secure refresh cookie is kept) acting from a unique IP.</summary>
    public HttpClient CreateHttpsClient(string? ip = null, bool handleCookies = true)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = handleCookies });
        client.DefaultRequestHeaders.Add(TestIpHeader, ip ?? RandomIp());
        return client;
    }

    public static string RandomIp() => $"10.{Random.Shared.Next(256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}";

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                using var scope = Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureDeleted();
            }
            catch
            {
                // Host never started (e.g. a startup-failure test); nothing to clean up.
            }
        }
        base.Dispose(disposing);
    }
}

internal sealed class TestClientIpStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (context.Request.Headers.TryGetValue(KultVibeApiFactory.TestIpHeader, out var ip) && IPAddress.TryParse(ip, out var address))
                context.Connection.RemoteIpAddress = address;
            await nextMiddleware();
        });
        next(app);
    };
}

public sealed class FakeEmailService : IEmailService
{
    private readonly List<string> _sent = new();
    public bool Fail { get; set; }
    public IReadOnlyList<string> Sent { get { lock (_sent) return _sent.ToList(); } }

    public Task SendWaitlistConfirmationAsync(string toEmail, string toName, CancellationToken ct = default)
    {
        if (Fail) throw new InvalidOperationException("Email provider unavailable (test)");
        lock (_sent) _sent.Add(toEmail);
        return Task.CompletedTask;
    }
}

/// <summary>Real time plus an offset that tests can only move forward (expiry tests).</summary>
public sealed class ShiftableClock : TimeProvider
{
    private TimeSpan _offset;
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
    public void Advance(TimeSpan by) => _offset += by;
}

/// <summary>Captures one-time codes so tests can read them like a user reading their inbox.</summary>
public sealed class FakeAuthEmailSender : IAuthEmailSender
{
    private readonly ConcurrentDictionary<string, List<(OtpPurpose Purpose, string Code)>> _codes = new();

    public Task SendOtpAsync(string toEmail, string? handle, string code, OtpPurpose purpose, CancellationToken ct = default)
    {
        var list = _codes.GetOrAdd(toEmail, _ => new List<(OtpPurpose, string)>());
        lock (list) list.Add((purpose, code));
        return Task.CompletedTask;
    }

    public string? LatestCode(string email, OtpPurpose purpose = OtpPurpose.VerifyEmail)
    {
        if (!_codes.TryGetValue(email.ToLowerInvariant(), out var list)) return null;
        lock (list) return list.LastOrDefault(c => c.Purpose == purpose).Code;
    }

    public int Count(string email, OtpPurpose purpose = OtpPurpose.VerifyEmail)
    {
        if (!_codes.TryGetValue(email.ToLowerInvariant(), out var list)) return 0;
        lock (list) return list.Count(c => c.Purpose == purpose);
    }
}

/// <summary>Captures SMS instead of sending: tests read the code like a user reading their phone.</summary>
public sealed class FakeSmsSender : ISmsSender
{
    private readonly ConcurrentQueue<(string Phone, string Message, string MessageId)> _sent = new();
    public IReadOnlyList<(string Phone, string Message, string MessageId)> Sent => _sent.ToList();

    public Task<SmsSendResult> SendAsync(string phone234, string message, CancellationToken ct = default)
    {
        var id = $"test-{Guid.NewGuid():N}";
        _sent.Enqueue((phone234, message, id));
        return Task.FromResult(new SmsSendResult(true, id));
    }

    public (string Code, string MessageId)? Latest(string phone234)
    {
        var last = _sent.LastOrDefault(s => s.Phone == phone234);
        if (last.Message is null) return null;
        var code = new string(last.Message.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return (code, last.MessageId);
    }
}

public sealed class FakeNotificationEmailSender : INotificationEmailSender
{
    private readonly ConcurrentQueue<(string To, string Subject)> _sent = new();
    public IReadOnlyList<(string To, string Subject)> Sent => _sent.ToList();

    public Task SendAsync(string toEmail, string? toName, string subject, string title, string body, string? link, CancellationToken ct = default)
    {
        _sent.Enqueue((toEmail, subject));
        return Task.CompletedTask;
    }
}
