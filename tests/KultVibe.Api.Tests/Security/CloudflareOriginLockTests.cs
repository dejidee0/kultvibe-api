using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

/// <summary>B5: with Features:CloudflareOnly on, only Cloudflare edges reach the API.</summary>
public class CloudflareOriginLockTests : IClassFixture<CloudflareOriginLockTests.LockedFactory>
{
    public sealed class LockedFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:CloudflareOnly"] = "true",
            // .test never resolves: the refresh fails and the built-in list stays.
            ["Cloudflare:RefreshUrlV4"] = "https://cloudflare-ranges.test/ips-v4",
            ["Cloudflare:RefreshUrlV6"] = "https://cloudflare-ranges.test/ips-v6",
        };
    }

    private readonly LockedFactory _factory;
    public CloudflareOriginLockTests(LockedFactory factory) => _factory = factory;

    [Fact]
    public async Task Direct_requests_are_refused_and_cloudflare_requests_pass()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.CreateHttpsClient("10.1.2.3").GetAsync("/api/health")).StatusCode);

        var viaCloudflare = _factory.CreateHttpsClient("173.245.48.10");
        viaCloudflare.DefaultRequestHeaders.Add(CloudflareOriginLockMiddleware.ConnectingIpHeader, "41.58.1.2");
        Assert.Equal(HttpStatusCode.OK, (await viaCloudflare.GetAsync("/api/health")).StatusCode);

        var v6 = _factory.CreateHttpsClient("2606:4700::1");
        Assert.Equal(HttpStatusCode.OK, (await v6.GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public async Task Acme_challenges_stay_reachable_directly()
    {
        // 404 (no such file), not 403: Let's Encrypt can still validate.
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateHttpsClient("10.1.2.3").GetAsync("/.well-known/acme-challenge/x")).StatusCode);
    }

    [Fact]
    public async Task The_visitor_ip_comes_from_cf_connecting_ip_so_per_ip_limits_see_visitors()
    {
        // Same Cloudflare edge, many visitors: each visitor gets their own search budget.
        for (var i = 0; i < 61; i++)
        {
            var c = _factory.CreateHttpsClient("162.158.1.1");
            c.DefaultRequestHeaders.Add(CloudflareOriginLockMiddleware.ConnectingIpHeader, KultVibeApiFactory.RandomIp());
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/search?q=abc")).StatusCode);
        }
    }

    [Fact]
    public void Ranges_parse_and_match_v4_v6_and_mapped_addresses()
    {
        var ranges = _factory.Services.GetRequiredService<CloudflareIpRanges>();
        Assert.True(ranges.Contains(IPAddress.Parse("104.16.0.1")));
        Assert.True(ranges.Contains(IPAddress.Parse("::ffff:104.16.0.1")));
        Assert.True(ranges.Contains(IPAddress.Parse("2a06:98c0::5")));
        Assert.False(ranges.Contains(IPAddress.Parse("8.8.8.8")));
        Assert.False(ranges.Contains(null));
    }
}
