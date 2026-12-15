using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Security;

/// <summary>Sign out everywhere, password change, and the shorter admin sessions. Clock moves: own factories.</summary>
public class SessionTests
{
    private static async Task<HttpResponseMessage> RevokeAllAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/sessions/revoke-all");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-KV-Client", "web");
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Sign_out_all_devices_kills_every_refresh_and_access_token()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        var phone = f.CreateHttpsClient();
        var laptop = f.CreateHttpsClient();
        var first = await phone.SignUpAsync(f, email);
        var second = (await (await laptop.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password })).BodyAsync<AuthResponse>()).Data!;
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetWithTokenAsync("/api/auth/me", second.AccessToken)).StatusCode);

        f.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.OK, (await RevokeAllAsync(phone, first.AccessToken)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await laptop.GetWithTokenAsync("/api/auth/me", second.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetWithTokenAsync("/api/auth/me", first.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await laptop.RefreshAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.RefreshAsync()).StatusCode);

        // Signing in again afterwards works.
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        var again = (await (await laptop.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password })).BodyAsync<AuthResponse>()).Data!;
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetWithTokenAsync("/api/auth/me", again.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_revokes_every_session_and_needs_the_current_password()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        var client = f.CreateHttpsClient();
        var other = f.CreateHttpsClient();
        var session = await client.SignUpAsync(f, email);
        await other.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password });

        var wrong = await client.SendWithTokenAsync(HttpMethod.Post, "/api/users/me/password", session.AccessToken, new { currentPassword = "not it at all", newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        f.Clock.Advance(TimeSpan.FromSeconds(2));
        var change = await client.SendWithTokenAsync(HttpMethod.Post, "/api/users/me/password", session.AccessToken, new { currentPassword = AuthHelpers.Password, newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.RefreshAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetWithTokenAsync("/api/auth/me", session.AccessToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", new { email, password = "a brand new passphrase" })).StatusCode);
    }

    [Fact]
    public async Task Admin_refresh_tokens_end_after_24_hours_while_players_keep_seven_days()
    {
        using var f = new KultVibeApiFactory();
        var admin = await f.CreateAdminAsync();
        var adminClient = f.CreateHttpsClient();
        var login = (await (await adminClient.PostAsJsonAsync("/api/auth/login", new { email = admin.Email, password = AuthHelpers.Password })).BodyAsync<AuthResponse>()).Data!;
        Assert.True((login.AccessTokenExpiresAt - f.Clock.GetUtcNow().UtcDateTime) <= TimeSpan.FromMinutes(15.1));
        var playerClient = f.CreateHttpsClient();
        await playerClient.SignUpAsync(f);

        f.Clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal(HttpStatusCode.OK, (await adminClient.RefreshAsync()).StatusCode);
        f.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        // Rotation did not extend the admin session.
        Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.RefreshAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await playerClient.RefreshAsync()).StatusCode);
    }
}
