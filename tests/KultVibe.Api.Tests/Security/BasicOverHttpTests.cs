using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;

namespace KultVibe.Api.Tests.Security;

/// <summary>G1 (ZAP "Weak Authentication Method"): the bootstrap Basic scheme is HTTPS-only.</summary>
public class BasicOverHttpTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public BasicOverHttpTests(KultVibeApiFactory factory) => _factory = factory;

    private static HttpRequestMessage Bootstrap() => new(HttpMethod.Post, "/api/admin/bootstrap")
    {
        Content = JsonContent.Create(new { email = "nobody@example.com" }),
        Headers = { Authorization = Phase2Helpers.Basic() },
    };

    [Fact]
    public async Task Over_http_basic_is_ignored_and_never_advertised()
    {
        var response = await _factory.CreateClient().SendAsync(Bootstrap());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(response.Headers.WwwAuthenticate, h => h.Scheme == "Basic");
    }

    [Fact]
    public async Task Over_https_basic_is_advertised_while_no_admin_exists()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/waitlist/summary");
        var response = await _factory.CreateHttpsClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Basic");
    }
}
