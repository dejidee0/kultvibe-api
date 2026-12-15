using KultVibe.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

/// <summary>
/// Reflects over every routed endpoint (controller actions, minimal APIs and SignalR hubs alike, through
/// the app's EndpointDataSource). Each must carry an explicit [Authorize(Policy = ...)] or be
/// [AllowAnonymous] and on the reviewed allow-list. A new endpoint without either fails the build.
/// </summary>
public class AuthCoverageTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public AuthCoverageTests(KultVibeApiFactory factory) => _factory = factory;

    public sealed record EndpointInfo(string Key, bool Anonymous, string[] Policies);

    public static IEnumerable<EndpointInfo> Endpoints(IServiceProvider services)
    {
        foreach (var endpoint in services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? new[] { "ANY" };
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!).ToArray();
            foreach (var method in methods)
                yield return new EndpointInfo($"{method} {endpoint.RoutePattern.RawText?.TrimStart('/')}", anonymous, policies);
        }
    }

    [Fact]
    public void Every_endpoint_names_a_policy_or_is_on_the_anonymous_allow_list()
    {
        _ = _factory.CreateClient();
        var endpoints = Endpoints(_factory.Services).ToList();
        Assert.NotEmpty(endpoints);

        var unprotected = endpoints.Where(e => !e.Anonymous && e.Policies.Length == 0).Select(e => e.Key).ToList();
        Assert.True(unprotected.Count == 0, "No [Authorize(Policy = ...)] or [AllowAnonymous]:\n" + string.Join("\n", unprotected));

        var unreviewed = endpoints.Where(e => e.Anonymous && !AnonymousEndpoints.Allowed.ContainsKey(e.Key)).Select(e => e.Key).ToList();
        Assert.True(unreviewed.Count == 0, "Anonymous but not in AnonymousEndpoints.Allowed:\n" + string.Join("\n", unreviewed));

        var stale = AnonymousEndpoints.Allowed.Keys.Where(k => !endpoints.Any(e => e.Key == k && e.Anonymous)).ToList();
        Assert.True(stale.Count == 0, "Allow-list entries with no matching anonymous endpoint:\n" + string.Join("\n", stale));
    }

    [Fact]
    public void Admin_routes_use_the_admin_policy_and_never_allow_anonymous()
    {
        _ = _factory.CreateClient();
        var admin = Endpoints(_factory.Services).Where(e => e.Key.Split(' ')[1].StartsWith("api/admin")).ToList();
        Assert.NotEmpty(admin);
        Assert.All(admin, e =>
        {
            Assert.False(e.Anonymous, e.Key);
            Assert.Contains(KultVibe.API.Auth.AuthPolicies.Admin, e.Policies);
        });
    }
}
