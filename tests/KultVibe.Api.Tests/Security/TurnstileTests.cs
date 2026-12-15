using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Security;

public class TurnstileTests : IClassFixture<TurnstileTests.TurnstileFactory>
{
    public const string GoodToken = "pass-token";

    /// <summary>Turnstile switched on with a fake verifier: tests never call Cloudflare.</summary>
    public sealed class TurnstileFactory : KultVibeApiFactory
    {
        public List<(string Token, string? Ip)> Checked { get; } = new();
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:Turnstile"] = "true", ["Turnstile:SiteKey"] = "site", ["Turnstile:SecretKey"] = "secret",
        };
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(s => { s.RemoveAll<ITurnstileVerifier>(); s.AddSingleton<ITurnstileVerifier>(new FakeVerifier(this)); });
        }
        private sealed class FakeVerifier : ITurnstileVerifier
        {
            private readonly TurnstileFactory _f;
            public FakeVerifier(TurnstileFactory f) => _f = f;
            public Task<bool> VerifyAsync(string token, string? remoteIp, CancellationToken ct = default)
            {
                lock (_f.Checked) _f.Checked.Add((token, remoteIp));
                return Task.FromResult(token == GoodToken);
            }
        }
    }

    private readonly TurnstileFactory _f;
    public TurnstileTests(TurnstileFactory f) => _f = f;

    private async Task<HttpStatusCode> Post(string url, object body, string? token)
    {
        var client = _f.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (token is not null) request.Headers.Add("X-Turnstile-Token", token);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Theory]
    [InlineData("/api/auth/register")]
    [InlineData("/api/auth/login")]
    [InlineData("/api/auth/resend-otp")]
    [InlineData("/api/auth/forgot-password")]
    [InlineData("/api/waitlist")]
    public async Task Protected_forms_need_a_valid_token(string url)
    {
        var email = AuthHelpers.NewEmail();
        object body = url == "/api/waitlist"
            ? new { fullName = "Ada Obi", email, userType = "Gamer", primaryGame = "EA FC" }
            : new { email, password = AuthHelpers.Password, acceptTerms = true };
        Assert.Equal(HttpStatusCode.BadRequest, await Post(url, body, null));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(url, body, "forged"));
        Assert.NotEqual(HttpStatusCode.BadRequest, await Post(url, body, GoodToken));
    }

    [Fact]
    public async Task The_failure_says_why_and_public_config_announces_turnstile()
    {
        var client = _f.CreateHttpsClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = AuthHelpers.NewEmail(), password = "x" });
        Assert.Contains("TurnstileFailed", (await response.BodyAsync<object>()).Errors!);
        var config = (await (await client.GetAsync("/api/public/config")).BodyAsync<PublicConfigDto>()).Data!;
        Assert.True(config.Turnstile);
    }
}
