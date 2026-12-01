using KultVibe.Application.Interfaces;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Infrastructure;

/// <summary>
/// Boots the real API pipeline against a throwaway SQL Server LocalDB database.
/// Never points at a remote database: the connection string is built here, and the
/// "Testing" environment means appsettings.Production.json and user-secrets are not loaded.
/// Each factory gets its own database (and its own rate-limiter state) and drops it on dispose.
/// </summary>
public sealed class KultVibeApiFactory : WebApplicationFactory<Program>
{
    public const string Environment = "Testing";

    /// <summary>
    /// Local SQL Server. Override with KULTVIBE_TEST_SQLSERVER (e.g. a Docker container on
    /// localhost) - it must still be a local/containerised server, never a shared one.
    /// </summary>
    public static string ServerConnection =>
        System.Environment.GetEnvironmentVariable("KULTVIBE_TEST_SQLSERVER")
        ?? @"Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True;TrustServerCertificate=True";

    public string DatabaseName { get; } = $"KultVibeTests_{Guid.NewGuid():N}";

    public FakeEmailService Email { get; } = new();

    public string ConnectionString => $"{ServerConnection};Database={DatabaseName}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.UseSetting("CORS:AllowedOrigins", "http://localhost:3000");
        builder.UseSetting("Admin:Username", "test-admin");
        builder.UseSetting("Admin:Password", "test-password");
        builder.UseSetting("Swagger:Enabled", "false");

        builder.ConfigureServices(services =>
        {
            // Never call Brevo from tests.
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(Email);
        });
    }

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
