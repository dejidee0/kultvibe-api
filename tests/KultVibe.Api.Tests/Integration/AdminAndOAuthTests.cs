using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Web;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Admin endpoints: Basic works until the first admin exists, then only the Admin role does.</summary>
public class AdminAccessTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public AdminAccessTests(KultVibeApiFactory factory) => _factory = factory;

    private static AuthenticationHeaderValue Basic(string user = "test-admin", string pass = "test-password")
        => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}")));

    [Fact]
    public async Task Admin_bootstrap_flow_from_basic_auth_to_admin_role()
    {
        var client = _factory.CreateHttpsClient();

        // 1. Anonymous and wrong Basic credentials are refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/waitlist")).StatusCode);
        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/admin/waitlist"))
        {
            wrong.Headers.Authorization = Basic(pass: "nope");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);
        }

        // 2. With no admin yet, the Phase 1 Basic credentials still work.
        using (var basic = new HttpRequestMessage(HttpMethod.Get, "/api/admin/waitlist"))
        {
            basic.Headers.Authorization = Basic();
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(basic)).StatusCode);
        }

        // 3. A normal signed-in user is not an admin.
        var ownerEmail = AuthHelpers.NewEmail();
        var owner = await _factory.CreateHttpsClient().SignUpAsync(_factory, ownerEmail);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetWithTokenAsync("/api/admin/waitlist", owner.AccessToken)).StatusCode);

        // 4. Basic grants the owner the Admin role (unknown email -> 404).
        using (var missing = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = AuthHelpers.NewEmail() }) })
        {
            missing.Headers.Authorization = Basic();
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(missing)).StatusCode);
        }
        using (var bootstrap = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = ownerEmail }) })
        {
            bootstrap.Headers.Authorization = Basic();
            var response = await client.SendAsync(bootstrap);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Admin", (await response.BodyAsync<UserDto>()).Data!.Roles);
        }

        // 5. Basic no longer works, and bootstrap cannot run again.
        using (var basicAfter = new HttpRequestMessage(HttpMethod.Get, "/api/admin/waitlist"))
        {
            basicAfter.Headers.Authorization = Basic();
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(basicAfter)).StatusCode);
        }

        // 6. The owner signs in again (new token carries the role) and has admin access.
        var ownerClient = _factory.CreateHttpsClient();
        var login = await ownerClient.PostAsJsonAsync("/api/auth/login", new { email = ownerEmail, password = AuthHelpers.Password });
        var firstToken = (await login.BodyAsync<AuthResponse>()).Data!.AccessToken;
        // Prompt 5 (A4): the bootstrapped admin must enrol in MFA before any admin screen works.
        var beforeMfa = await client.GetWithTokenAsync("/api/admin/waitlist", firstToken);
        Assert.Equal(HttpStatusCode.Forbidden, beforeMfa.StatusCode);
        Assert.Contains("MfaRequired", (await beforeMfa.BodyAsync<object>()).Errors!);
        var (adminToken, _) = await ownerClient.EnrolMfaAsync(_factory, firstToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/waitlist", adminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/waitlist/summary", adminToken)).StatusCode);

        // 6b. Bootstrap refuses once any admin exists: Basic is forbidden, and even an admin gets 409
        //     when trying to bootstrap a second verified account.
        var secondEmail = AuthHelpers.NewEmail();
        var second = await _factory.CreateHttpsClient().SignUpAsync(_factory, secondEmail);
        using (var basicAgain = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = secondEmail }) })
        {
            basicAgain.Headers.Authorization = Basic();
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(basicAgain)).StatusCode);
        }
        using (var asAdmin = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = secondEmail }) })
        {
            asAdmin.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminToken);
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(asAdmin)).StatusCode);
        }
        var relogin = await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email = secondEmail, password = AuthHelpers.Password });
        var secondToken = (await relogin.BodyAsync<AuthResponse>()).Data!.AccessToken;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetWithTokenAsync("/api/admin/waitlist", secondToken)).StatusCode);
        _ = second;

        // 7. Other users still cannot, and a forged admin token is rejected.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetWithTokenAsync("/api/admin/waitlist", owner.AccessToken)).StatusCode);
        var forged = AuthEndpointTests.ForgeToken(Guid.NewGuid(), "a-completely-different-secret-0123456789-abcdef");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetWithTokenAsync("/api/admin/waitlist", forged)).StatusCode);
    }
}

/// <summary>Accounts switched off (production default): every account endpoint is 404, the waitlist still works.</summary>
public class AccountsClosedTests : IClassFixture<AccountsClosedTests.ClosedFactory>
{
    public sealed class ClosedFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:AccountsOpen"] = "false",
            ["Jwt:Secret"] = "",
        };
    }

    private readonly ClosedFactory _factory;
    public AccountsClosedTests(ClosedFactory factory) => _factory = factory;

    [Theory]
    [InlineData("POST", "/api/auth/register")]
    [InlineData("POST", "/api/auth/verify-otp")]
    [InlineData("POST", "/api/auth/resend-otp")]
    [InlineData("POST", "/api/auth/login")]
    [InlineData("POST", "/api/auth/forgot-password")]
    [InlineData("POST", "/api/auth/reset-password")]
    [InlineData("GET", "/api/auth/oauth/providers")]
    [InlineData("GET", "/api/auth/oauth/google/start")]
    public async Task Account_endpoints_answer_404(string method, string url)
    {
        var client = _factory.CreateHttpsClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = JsonContent.Create(new { email = "a@example.com", password = "whatever-123", code = "123456", newPassword = "whatever-123" });
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Waitlist_and_health_still_work_without_a_jwt_secret()
    {
        var client = _factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/waitlist/count")).StatusCode);
    }
}

/// <summary>Google / Discord sign-in with a fake provider: state, PKCE, one-time code, no tokens in URLs.</summary>
public class OAuthTests : IClassFixture<OAuthTests.OAuthFactory>
{
    public sealed class OAuthFactory : KultVibeApiFactory
    {
        public FakeProvider Google { get; } = new(ExternalProvider.Google);

        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:OAuthGoogle"] = "true",
            ["Features:OAuthDiscord"] = "false",
            ["OAuth:ApiBaseUrl"] = "https://localhost",
            ["OAuth:FrontendBaseUrl"] = "https://app.example.test",
            ["OAuth:Google:ClientId"] = "google-client",
            ["OAuth:Google:ClientSecret"] = "google-secret",
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOAuthProviderClient>();
                services.AddSingleton<IOAuthProviderClient>(Google);
            });
        }
    }

    public sealed class FakeProvider : IOAuthProviderClient
    {
        public FakeProvider(ExternalProvider provider) => Provider = provider;
        public ExternalProvider Provider { get; }
        public ExternalIdentity Next { get; set; } = new("g-1", "oauth@example.com", true, "OAuth User");
        public string? LastVerifier { get; private set; }

        public string BuildAuthorizeUrl(OAuthClient client, string redirectUri, string state, string codeChallenge)
            => $"https://provider.test/authorize?client_id={client.ClientId}&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={state}&code_challenge={codeChallenge}&code_challenge_method=S256";

        public Task<ExternalIdentity> ExchangeCodeAsync(OAuthClient client, string redirectUri, string code, string codeVerifier, CancellationToken ct = default)
        {
            LastVerifier = codeVerifier;
            return code == "good-code" ? Task.FromResult(Next) : throw new HttpRequestException("bad code");
        }
    }

    private readonly OAuthFactory _factory;
    public OAuthTests(OAuthFactory factory) => _factory = factory;

    private HttpClient NoRedirectClient()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(KultVibeApiFactory.TestIpHeader, KultVibeApiFactory.RandomIp());
        return client;
    }

    [Fact]
    public async Task Providers_lists_only_enabled_ones_and_disabled_provider_is_404()
    {
        var client = NoRedirectClient();
        var providers = await (await client.GetAsync("/api/auth/oauth/providers")).BodyAsync<string[]>();
        Assert.Equal(new[] { "google" }, providers.Data);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/auth/oauth/discord/start")).StatusCode);
    }

    [Fact]
    public async Task Full_flow_state_pkce_one_time_code_exchange()
    {
        var email = AuthHelpers.NewEmail();
        _factory.Google.Next = new ExternalIdentity($"g-{Guid.NewGuid():N}", email, true, "OAuth User");
        var client = NoRedirectClient();

        var start = await client.GetAsync("/api/auth/oauth/google/start?returnTo=/onboarding");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        var state = authorize["state"]!;
        var challenge = authorize["code_challenge"]!;
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal("https://localhost/api/auth/oauth/google/callback", authorize["redirect_uri"]);

        var callback = await client.GetAsync($"/api/auth/oauth/google/callback?code=good-code&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var landing = callback.Headers.Location!;
        Assert.Equal("https://app.example.test/login", landing.GetLeftPart(UriPartial.Path));
        var landingQuery = HttpUtility.ParseQueryString(landing.Query);
        Assert.Equal("/onboarding", landingQuery["returnTo"]);
        Assert.DoesNotContain("token", landing.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(challenge, OAuthService.CodeChallenge(_factory.Google.LastVerifier!));

        // The state is single-use.
        var replayState = await client.GetAsync($"/api/auth/oauth/google/callback?code=good-code&state={Uri.EscapeDataString(state)}");
        Assert.Contains("oauth_error=1", replayState.Headers.Location!.Query);

        var exchange = await client.PostAsJsonAsync("/api/auth/oauth/exchange", new { code = landingQuery["oauth_code"] });
        Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
        var session = (await exchange.BodyAsync<AuthResponse>()).Data!;
        Assert.Equal(email, session.User.Email);
        Assert.True(session.User.EmailVerified);
        Assert.NotNull(AuthHelpers.RefreshCookieFrom(exchange));

        // The exchange code is single-use.
        var again = await client.PostAsJsonAsync("/api/auth/oauth/exchange", new { code = landingQuery["oauth_code"] });
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    [Fact]
    public async Task Bad_state_unverified_email_or_failed_exchange_redirect_to_login_error()
    {
        var client = NoRedirectClient();
        var bogus = await client.GetAsync("/api/auth/oauth/google/callback?code=good-code&state=not-a-real-state");
        Assert.EndsWith("/login?oauth_error=1", bogus.Headers.Location!.ToString());

        var start = await client.GetAsync("/api/auth/oauth/google/start");
        var state = HttpUtility.ParseQueryString(start.Headers.Location!.Query)["state"]!;
        var failed = await client.GetAsync($"/api/auth/oauth/google/callback?code=bad-code&state={Uri.EscapeDataString(state)}");
        Assert.EndsWith("/login?oauth_error=1", failed.Headers.Location!.ToString());

        _factory.Google.Next = new ExternalIdentity($"g-{Guid.NewGuid():N}", AuthHelpers.NewEmail(), EmailVerified: false, null);
        var start2 = await client.GetAsync("/api/auth/oauth/google/start");
        var state2 = HttpUtility.ParseQueryString(start2.Headers.Location!.Query)["state"]!;
        var unverified = await client.GetAsync($"/api/auth/oauth/google/callback?code=good-code&state={Uri.EscapeDataString(state2)}");
        Assert.EndsWith("/login?oauth_error=1", unverified.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Return_to_cannot_point_off_site()
    {
        var client = NoRedirectClient();
        _factory.Google.Next = new ExternalIdentity($"g-{Guid.NewGuid():N}", AuthHelpers.NewEmail(), true, null);
        var start = await client.GetAsync("/api/auth/oauth/google/start?returnTo=//evil.example/steal");
        var state = HttpUtility.ParseQueryString(start.Headers.Location!.Query)["state"]!;
        var callback = await client.GetAsync($"/api/auth/oauth/google/callback?code=good-code&state={Uri.EscapeDataString(state)}");
        Assert.Equal("/dashboard", HttpUtility.ParseQueryString(callback.Headers.Location!.Query)["returnTo"]);
    }
}
