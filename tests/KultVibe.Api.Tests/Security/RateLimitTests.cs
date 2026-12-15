using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

/// <summary>B4: every write is limited per user, public reads per IP; rejections say when to retry.</summary>
public class RateLimitTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public RateLimitTests(KultVibeApiFactory factory) => _factory = factory;

    private static readonly string[] PublicReadPrefixes = { "api/leaderboards", "api/players", "api/search", "api/tournaments", "api/public", "api/waitlist" };

    private IEnumerable<(string Key, bool Anonymous, string? Policy)> Endpoints()
    {
        _ = _factory.CreateClient();
        foreach (var endpoint in _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var anonymous = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null;
            var policy = endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? new[] { "ANY" })
                yield return ($"{method} {endpoint.RoutePattern.RawText?.TrimStart('/')}", anonymous, policy);
        }
    }

    [Fact]
    public void Anonymous_writes_and_public_reads_each_have_their_own_limit()
    {
        // Signed-in writes are covered by the global per-user limiter; anonymous ones need a named policy.
        var anonymousWrites = Endpoints().Where(e => e.Anonymous && !e.Key.StartsWith("GET ") && !e.Key.StartsWith("HEAD ") && e.Policy is null).Select(e => e.Key).ToList();
        Assert.True(anonymousWrites.Count == 0, "Anonymous write without [EnableRateLimiting]:\n" + string.Join("\n", anonymousWrites));

        var publicReads = Endpoints().Where(e => e.Key.StartsWith("GET ") && PublicReadPrefixes.Any(p => e.Key[4..].StartsWith(p)) && e.Policy is null).Select(e => e.Key).ToList();
        Assert.True(publicReads.Count == 0, "Search, leaderboard or profile read without a per-IP limit:\n" + string.Join("\n", publicReads));
    }

    public sealed class TightFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Security:RateLimits:UserWritesPer15Minutes"] = "3",
        };
    }

    [Fact]
    public async Task Writes_are_limited_per_user_across_ips_with_retry_after()
    {
        using var f = new TightFactory();
        var p = await f.CreatePlayerAsync();
        var q = await f.CreatePlayerAsync();
        // CreatePlayerAsync used one write (the profile patch); each Send below comes from a new IP.
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.OK, (await f.Send(HttpMethod.Post, "/api/notifications/read-all", p.Token)).StatusCode);
        var limited = await f.Send(HttpMethod.Post, "/api/notifications/read-all", p.Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.InRange(int.Parse(limited.Headers.GetValues("Retry-After").Single()), 1, 900);
        // Reads and other users are unaffected.
        Assert.Equal(HttpStatusCode.OK, (await f.Send(HttpMethod.Get, "/api/notifications", p.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Send(HttpMethod.Post, "/api/notifications/read-all", q.Token)).StatusCode);
    }

    [Fact]
    public async Task Public_reads_return_429_with_retry_after_per_ip()
    {
        var client = _factory.CreateHttpsClient(KultVibeApiFactory.RandomIp());
        HttpResponseMessage? last = null;
        for (var i = 0; i < 61; i++) last = await client.GetAsync("/api/search?q=abc");
        Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
        Assert.True(last.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateHttpsClient().GetAsync("/api/search?q=abc")).StatusCode);
    }
}
