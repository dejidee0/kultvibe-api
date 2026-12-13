using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Infrastructure;

public sealed record TestPlayer(Guid Id, string Email, string Handle, string Token);

public static class Phase2Helpers
{
    public static AuthenticationHeaderValue Basic() => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("test-admin:test-password")));

    public static string NewHandle() => $"p{Guid.NewGuid():N}"[..14];

    /// <summary>Registers (optionally with a referral code), verifies and sets a handle and city.</summary>
    public static async Task<TestPlayer> CreatePlayerAsync(this KultVibeApiFactory factory, string city = "Lagos", string? referralCode = null, string? email = null, string userType = "Gamer")
    {
        email ??= AuthHelpers.NewEmail();
        var client = factory.CreateHttpsClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = AuthHelpers.Password, referralCode, userType, acceptTerms = true });
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        var code = factory.AuthEmail.LatestCode(email) ?? throw new InvalidOperationException("No code was emailed");
        var verify = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var session = (await verify.BodyAsync<AuthResponse>()).Data!;
        var handle = NewHandle();
        var patch = await client.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", session.AccessToken, new { handle, city, region = "South West", completeOnboarding = true });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        return new TestPlayer(session.User.Id, email, handle, session.AccessToken);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<KultVibeApiFactory, Task<TestPlayer>> SharedAdmins = new();

    /// <summary>One admin per factory, created on first use: for test classes whose tests each need an admin.</summary>
    public static Task<TestPlayer> SharedAdminAsync(this KultVibeApiFactory factory)
    {
        lock (SharedAdmins) return SharedAdmins.GetValue(factory, f => f.CreateAdminAsync());
    }

    /// <summary>The first admin for this factory: Basic bootstrap, then a fresh token carrying the role.</summary>
    public static Task<TestPlayer> CreateAdminAsync(this KultVibeApiFactory factory) => factory.CreateAdminWithEmailAsync(null);

    public static async Task<TestPlayer> CreateAdminWithEmailAsync(this KultVibeApiFactory factory, string? email)
    {
        var player = await factory.CreatePlayerAsync(email: email);
        var client = factory.CreateHttpsClient();
        using (var bootstrap = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = player.Email }) })
        {
            bootstrap.Headers.Authorization = Basic();
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(bootstrap)).StatusCode);
        }
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = player.Email, password = AuthHelpers.Password });
        var token = (await login.BodyAsync<AuthResponse>()).Data!.AccessToken;
        return player with { Token = token };
    }

    public static Task<HttpResponseMessage> Send(this KultVibeApiFactory factory, HttpMethod method, string url, string? token = null, object? body = null)
    {
        var client = factory.CreateHttpsClient();
        var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    public static async Task<T> DataAsync<T>(this Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await call;
        if (response.StatusCode != expected)
            Assert.Fail($"Expected {(int)expected} but got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.BodyAsync<T>()).Data!;
    }

    public static object TournamentBody(string title = "Lagos Open", string game = "EA FC", int capacity = 16, int? minElo = null, DateTime? deadline = null, DateTime? startsAt = null)
        => new
        {
            title, game, format = "SingleElimination", capacity,
            registrationDeadline = deadline ?? DateTime.UtcNow.AddDays(2),
            startsAt = startsAt ?? DateTime.UtcNow.AddDays(3),
            minElo, prizeDescription = "Trophy and bragging rights", rules = "Best of three.", schedule = "Group stage 6pm, final 9pm.", city = "Lagos",
        };
}
