using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Auth;

namespace KultVibe.Api.Tests.Security;

/// <summary>C3: the refresh cookie is __Host- prefixed and cookie endpoints check the header and Origin.</summary>
public class CsrfTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public CsrfTests(KultVibeApiFactory factory) => _factory = factory;

    private async Task<string> SignInCookieAsync()
    {
        var client = _factory.CreateHttpsClient(handleCookies: false);
        var email = (await client.SignUpAsync(_factory)).User.Email;
        var signIn = await client.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password });
        return AuthHelpers.RefreshCookieFrom(signIn)!;
    }

    private Task<HttpResponseMessage> RefreshAsync(string cookie, string? origin, bool header = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("Cookie", cookie);
        if (header) request.Headers.Add(RequiresClientHeaderAttribute.HeaderName, "web");
        if (origin is not null) request.Headers.Add("Origin", origin);
        return _factory.CreateHttpsClient(handleCookies: false).SendAsync(request);
    }

    [Fact]
    public async Task Cross_site_origins_and_missing_headers_are_refused()
    {
        var token = await SignInCookieAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync($"{RefreshCookieOptions.CookieName}={token}", "http://localhost:3000", header: false)).StatusCode);
        var evil = await RefreshAsync($"{RefreshCookieOptions.CookieName}={token}", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, evil.StatusCode);
        Assert.Equal(RequiresClientHeaderAttribute.BadOriginMessage, (await evil.BodyAsync<object>()).Message);

        // The token was not consumed by the refused calls.
        var ok = await RefreshAsync($"{RefreshCookieOptions.CookieName}={token}", "http://localhost:3000");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        // Non-browser clients send no Origin.
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync($"{RefreshCookieOptions.CookieName}={AuthHelpers.RefreshCookieFrom(ok)}", null)).StatusCode);
    }

    [Fact]
    public async Task The_legacy_cookie_still_works_once_and_is_replaced()
    {
        var token = await SignInCookieAsync();
        var response = await RefreshAsync($"{RefreshCookieOptions.LegacyCookieName}={token}", "http://localhost:3000");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        var current = Assert.Single(cookies, c => c.StartsWith(RefreshCookieOptions.CookieName + "="));
        Assert.Contains("path=/;", current + ";", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", current, StringComparison.OrdinalIgnoreCase);
        var legacy = Assert.Single(cookies, c => c.StartsWith(RefreshCookieOptions.LegacyCookieName + "="));
        Assert.Contains("expires=Thu, 01 Jan 1970", legacy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth", legacy, StringComparison.OrdinalIgnoreCase);
    }
}
