using System.Net;
using System.Text.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Controllers;

namespace KultVibe.Api.Tests.Security;

/// <summary>F3: /api/health stays public and minimal; /api/health/ready is admin-only and checks the database.</summary>
public class HealthReadyTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public HealthReadyTests(KultVibeApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Public_health_shows_only_status_and_time()
    {
        var response = await _factory.CreateHttpsClient().GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = doc.RootElement.GetProperty("data").EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "status", "timestamp" }, names);
    }

    [Fact]
    public async Task Ready_is_refused_to_anonymous_callers_and_players()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateHttpsClient().GetAsync("/api/health/ready")).StatusCode);
        var player = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.Send(HttpMethod.Get, "/api/health/ready", player.Token)).StatusCode);
    }

    [Fact]
    public async Task Ready_checks_the_database_for_admins()
    {
        var admin = await _factory.SharedAdminAsync();
        var ready = await _factory.Send(HttpMethod.Get, "/api/health/ready", admin.Token).DataAsync<ReadinessDto>();
        Assert.Equal("ready", ready.Status);
        Assert.Equal("ok", ready.Database);
        Assert.Equal(0, ready.PendingMigrations);
        Assert.StartsWith("kultvibe-api@", ready.Release);
        var raw = await (await _factory.Send(HttpMethod.Get, "/api/health/ready", admin.Token)).Content.ReadAsStringAsync();
        foreach (var secret in new[] { "Server=", "Password", "localdb", "Dsn" }) Assert.DoesNotContain(secret, raw, StringComparison.OrdinalIgnoreCase);
    }
}
