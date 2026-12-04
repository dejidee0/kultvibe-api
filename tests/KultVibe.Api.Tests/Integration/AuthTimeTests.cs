using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Integration;

/// <summary>
/// Expiry and cooldown tests. Each moves the clock forward, and a fake clock cannot go back,
/// so every test runs on its own factory and database.
/// </summary>
public class AuthTimeTests
{
    [Fact]
    public async Task Verify_otp_code_expires_after_10_minutes()
    {
        using var factory = new KultVibeApiFactory();
        var client = factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.RegisterAsync(email);
        var code = factory.AuthEmail.LatestCode(email);
        factory.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        var response = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Resend_otp_replaces_the_old_code_and_enforces_a_cooldown_for_any_email()
    {
        using var factory = new KultVibeApiFactory();
        var client = factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.RegisterAsync(email);
        var first = factory.AuthEmail.LatestCode(email);

        factory.Clock.Advance(TimeSpan.FromSeconds(61));
        var resend = await client.PostAsJsonAsync("/api/auth/resend-otp", new { email });
        Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);
        var second = factory.AuthEmail.LatestCode(email);
        Assert.Equal(2, factory.AuthEmail.Count(email));

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/auth/resend-otp", new { email })).StatusCode);

        // The same reply shape for an address with no account.
        var unknown = AuthHelpers.NewEmail();
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/auth/resend-otp", new { email = unknown })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/auth/resend-otp", new { email = unknown })).StatusCode);

        if (first != second)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code = first })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code = second })).StatusCode);
    }

    [Fact]
    public async Task Login_before_verification_returns_403_with_code_and_sends_a_new_code()
    {
        using var factory = new KultVibeApiFactory();
        var client = factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.RegisterAsync(email);
        factory.Clock.Advance(TimeSpan.FromSeconds(61));

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AuthService.NotVerifiedCode, (await response.BodyAsync<object>()).Errors!);
        Assert.Equal(2, factory.AuthEmail.Count(email));
    }

    [Fact]
    public async Task Refresh_token_expires_after_7_days()
    {
        using var factory = new KultVibeApiFactory();
        var client = factory.CreateHttpsClient();
        await client.SignUpAsync(factory);
        factory.Clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.RefreshAsync()).StatusCode);
    }
}
