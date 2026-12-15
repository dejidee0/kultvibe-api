using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Security;

/// <summary>Login lockout with exponential backoff. The clock moves, so each test has its own factory.</summary>
public class LockoutTests
{
    private static Task<HttpResponseMessage> Login(KultVibeApiFactory f, string email, string password, string ip)
        => f.CreateHttpsClient(ip).PostAsJsonAsync("/api/auth/login", new { email, password });

    [Fact]
    public async Task Five_failures_lock_the_account_with_a_doubling_delay_and_a_generic_reply()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        await f.CreateHttpsClient().SignUpAsync(f, email);

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(f, email, "wrong password", KultVibeApiFactory.RandomIp())).StatusCode);

        // Even the right password waits; the reply does not say whether the account exists.
        var locked = await Login(f, email, AuthHelpers.Password, KultVibeApiFactory.RandomIp());
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal(AuthService.TooManyAttemptsMessage, (await locked.BodyAsync<object>()).Message);
        Assert.InRange(int.Parse(locked.Headers.GetValues("Retry-After").Single()), 25, 30);

        f.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(f, email, "wrong password", KultVibeApiFactory.RandomIp())).StatusCode);
        var doubled = await Login(f, email, AuthHelpers.Password, KultVibeApiFactory.RandomIp());
        Assert.InRange(int.Parse(doubled.Headers.GetValues("Retry-After").Single()), 55, 60);

        f.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.OK, (await Login(f, email, AuthHelpers.Password, KultVibeApiFactory.RandomIp())).StatusCode);
        // Success clears the account's counter.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(f, email, "wrong password", KultVibeApiFactory.RandomIp())).StatusCode);
    }

    [Fact]
    public async Task Unknown_emails_lock_exactly_like_real_ones()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        for (var i = 0; i < 5; i++) await Login(f, email, "x", KultVibeApiFactory.RandomIp());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(f, email, "x", KultVibeApiFactory.RandomIp())).StatusCode);
    }

    [Fact]
    public async Task An_ip_guessing_across_many_accounts_is_locked_too()
    {
        using var f = new KultVibeApiFactory();
        var ip = KultVibeApiFactory.RandomIp();
        for (var i = 0; i < 5; i++) await Login(f, AuthHelpers.NewEmail(), "x", ip);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(f, AuthHelpers.NewEmail(), "x", ip)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(f, AuthHelpers.NewEmail(), "x", KultVibeApiFactory.RandomIp())).StatusCode);
    }

    [Fact]
    public async Task The_owner_is_emailed_after_ten_wrong_passwords()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        await f.CreateHttpsClient().SignUpAsync(f, email);
        for (var i = 1; i <= 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(f, email, "wrong password", KultVibeApiFactory.RandomIp())).StatusCode);
            f.Clock.Advance(TimeSpan.FromMinutes(9));
        }
        Assert.Contains(f.NotificationEmail.Sent, m => m.To == email && m.Subject.Contains("trying to sign in"));
    }
}
