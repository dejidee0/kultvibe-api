using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace KultVibe.Api.Tests.Integration;

public class HealthEndpointTests : IClassFixture<KultVibeApiFactory>
{
    private readonly HttpClient _client;
    public HealthEndpointTests(KultVibeApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Get_health_returns_200_envelope()
    {
        var response = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<object>>();
        Assert.True(body!.Success);
    }

    [Fact]
    public async Task Head_health_returns_200_without_body()
    {
        var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/health"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }
}

/// <summary>Own factory so the per-IP limiter state is not shared with other tests.</summary>
public class ExistsRateLimitTests : IClassFixture<KultVibeApiFactory>
{
    private readonly HttpClient _client;
    public ExistsRateLimitTests(KultVibeApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Exists_is_throttled_per_ip_with_envelope()
    {
        for (var i = 0; i < RateLimitPolicies.WaitlistExistsPermitLimit; i++)
        {
            var ok = await _client.GetAsync($"/api/waitlist/exists/probe{i}@example.com");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var limited = await _client.GetAsync("/api/waitlist/exists/one-more@example.com");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var body = await limited.Content.ReadFromJsonAsync<ApiResponse<object>>();
        Assert.False(body!.Success);
        Assert.Equal("Too many requests. Please try again later.", body.Message);
    }
}

public class CorsStartupTests
{
    [Fact]
    public void Production_startup_fails_when_cors_origins_are_empty()
    {
        // Empty temp content root: no appsettings*.json (and so never the real
        // appsettings.Production.json) is loaded. The connection string is a local
        // placeholder; the check must throw before the database is touched.
        var contentRoot = Directory.CreateTempSubdirectory("kultvibe-cors-test").FullName;
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseContentRoot(contentRoot);
                builder.UseEnvironment("Production");
                builder.UseSetting("CORS:AllowedOrigins", "");
                // Production also requires the E1 keys (checked earlier in startup); throwaway values per run.
                builder.UseSetting("DataProtection:MasterKey", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
                builder.UseSetting("Encryption:IndexKey", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)));
                builder.UseSetting("DataProtection:KeysPath", Path.Combine(contentRoot, "keys"));
                builder.UseSetting("ConnectionStrings:DefaultConnection",
                    $"{KultVibeApiFactory.ServerConnection};Database=KultVibeTests_MustNotBeCreated");
            });

            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            var inner = ex as InvalidOperationException ?? ex.InnerException as InvalidOperationException;
            Assert.NotNull(inner);
            Assert.Contains("CORS:AllowedOrigins is empty", inner!.Message);
        }
        finally
        {
            Directory.Delete(contentRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Development_style_environments_still_start_with_configured_origins()
    {
        using var factory = new KultVibeApiFactory();
        var response = await factory.CreateClient().GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
