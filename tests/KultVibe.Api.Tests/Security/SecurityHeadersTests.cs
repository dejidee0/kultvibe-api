using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;

namespace KultVibe.Api.Tests.Security;

/// <summary>C1: hardening headers on success, error and not-found responses alike.</summary>
public class SecurityHeadersTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public SecurityHeadersTests(KultVibeApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("/api/health", HttpStatusCode.OK)]
    [InlineData("/api/auth/me", HttpStatusCode.Unauthorized)]
    [InlineData("/api/no-such-route", HttpStatusCode.NotFound)]
    [InlineData("/.well-known/acme-challenge/none", HttpStatusCode.NotFound)]
    public async Task Every_response_carries_the_headers(string url, HttpStatusCode status)
    {
        var response = await _factory.CreateHttpsClient().GetAsync(url);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(SecurityHeadersMiddleware.Hsts, Assert.Single(response.Headers.GetValues("Strict-Transport-Security")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("strict-origin-when-cross-origin", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal(SecurityHeadersMiddleware.ApiCsp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.False(response.Headers.Contains("Server"));
        Assert.False(response.Headers.Contains("X-Powered-By"));
    }

    [Fact]
    public void Web_config_removes_the_iis_headers()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "KultVibe.API", "web.config");
        var xml = File.ReadAllText(path);
        Assert.Contains("removeServerHeader=\"true\"", xml);
        Assert.Contains("<remove name=\"X-Powered-By\" />", xml);
    }
}
