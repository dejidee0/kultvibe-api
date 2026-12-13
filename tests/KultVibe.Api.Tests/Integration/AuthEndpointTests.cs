using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Every /api/auth endpoint through the real pipeline and a local database.</summary>
public class AuthEndpointTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public AuthEndpointTests(KultVibeApiFactory factory) => _factory = factory;

    // ---- register ----

    [Fact]
    public async Task Register_returns_202_generic_message_and_emails_a_6_digit_code()
    {
        var client = _factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        var response = await client.RegisterAsync(email);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.BodyAsync<GenericAuthMessage>();
        Assert.True(body.Success);
        Assert.Equal(AuthService.CodeSentMessage, body.Data!.Message);
        Assert.Matches("^[0-9]{6}$", _factory.AuthEmail.LatestCode(email));
    }

    [Fact]
    public async Task Register_with_an_existing_verified_email_gives_the_same_reply_and_sends_nothing()
    {
        var client = _factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.SignUpAsync(_factory, email);
        var sentBefore = _factory.AuthEmail.Count(email);

        var again = await _factory.CreateHttpsClient().RegisterAsync(email, "a different password");
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(AuthService.CodeSentMessage, (await again.BodyAsync<GenericAuthMessage>()).Data!.Message);
        Assert.Equal(sentBefore, _factory.AuthEmail.Count(email));
    }

    [Fact]
    public async Task Register_validates_password_length_email_and_brand_company()
    {
        var client = _factory.CreateHttpsClient();
        var shortPassword = await client.RegisterAsync(AuthHelpers.NewEmail(), "short");
        Assert.Equal(HttpStatusCode.BadRequest, shortPassword.StatusCode);
        Assert.Contains("Password must be at least 8 characters", (await shortPassword.BodyAsync<object>()).Errors!);

        var badEmail = await client.RegisterAsync("nope", AuthHelpers.Password);
        Assert.Contains("Please enter a valid email address", (await badEmail.BodyAsync<object>()).Errors!);

        var brand = await client.PostAsJsonAsync("/api/auth/register", new { email = AuthHelpers.NewEmail(), password = AuthHelpers.Password, userType = "Brand", acceptTerms = true });
        Assert.Contains("Company name is required for brands", (await brand.BodyAsync<object>()).Errors!);

        // A long passphrase with no digits is fine (TDD 9: length only).
        var passphrase = await client.RegisterAsync(AuthHelpers.NewEmail(), "a long passphrase with no digits at all");
        Assert.Equal(HttpStatusCode.Accepted, passphrase.StatusCode);
    }

    [Fact]
    public async Task Register_rejects_a_taken_handle_with_409()
    {
        var handle = AuthHelpers.NewHandle();
        var client = _factory.CreateHttpsClient();
        var first = await client.PostAsJsonAsync("/api/auth/register", new { email = AuthHelpers.NewEmail(), password = AuthHelpers.Password, handle, acceptTerms = true });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var second = await client.PostAsJsonAsync("/api/auth/register", new { email = AuthHelpers.NewEmail(), password = AuthHelpers.Password, handle = handle.ToUpperInvariant(), acceptTerms = true });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("This handle is taken", (await second.BodyAsync<object>()).Message);
    }

    [Fact]
    public async Task Register_is_rate_limited_per_ip()
    {
        var client = _factory.CreateHttpsClient();
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Accepted, (await client.RegisterAsync(AuthHelpers.NewEmail())).StatusCode);
        var limited = await client.RegisterAsync(AuthHelpers.NewEmail());
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.False((await limited.BodyAsync<object>()).Success);
    }

    // ---- verify-otp / resend-otp ----

    [Fact]
    public async Task Verify_otp_signs_in_returns_access_token_and_sets_an_httponly_secure_cookie()
    {
        var client = _factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.RegisterAsync(email);
        var response = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code = _factory.AuthEmail.LatestCode(email) });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var session = (await response.BodyAsync<AuthResponse>()).Data!;
        Assert.False(string.IsNullOrEmpty(session.AccessToken));
        Assert.True(session.User.EmailVerified);
        Assert.Equal(email, session.User.Email);
        Assert.InRange(session.AccessTokenExpiresAt, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(14), _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(16));

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-kv_refresh="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/;", cookie + ";", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refresh", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Verify_otp_wrong_code_fails_and_locks_after_five_attempts()
    {
        var client = _factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        await client.RegisterAsync(email);
        var code = _factory.AuthEmail.LatestCode(email)!;
        var wrong = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
        {
            var bad = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code = wrong });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains(AuthService.InvalidCodeMessage, (await bad.BodyAsync<object>()).Errors!);
        }
        // The right code no longer works: the code allowed 5 attempts.
        var locked = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code });
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
    }

    // ---- login ----

    [Fact]
    public async Task Login_succeeds_for_a_verified_account()
    {
        var email = AuthHelpers.NewEmail();
        await _factory.CreateHttpsClient().SignUpAsync(_factory, email);
        var response = await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email = email.ToUpperInvariant(), password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(AuthHelpers.RefreshCookieFrom(response));
    }

    [Fact]
    public async Task Login_wrong_password_and_unknown_email_get_the_same_401()
    {
        var email = AuthHelpers.NewEmail();
        await _factory.CreateHttpsClient().SignUpAsync(_factory, email);
        var client = _factory.CreateHttpsClient();

        var wrong = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "wrong password" });
        var unknown = await client.PostAsJsonAsync("/api/auth/login", new { email = AuthHelpers.NewEmail(), password = "wrong password" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(AuthService.InvalidLoginMessage, (await wrong.BodyAsync<object>()).Message);
        Assert.Equal(AuthService.InvalidLoginMessage, (await unknown.BodyAsync<object>()).Message);
    }

    [Fact]
    public async Task Login_is_locked_per_email_after_5_failures()
    {
        var email = AuthHelpers.NewEmail();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email, password = "wrong password" })).StatusCode);
        var limited = await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email, password = "wrong password" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    // ---- refresh / logout ----

    [Fact]
    public async Task Refresh_rotates_the_cookie_and_returns_a_new_access_token()
    {
        var client = _factory.CreateHttpsClient();
        await client.SignUpAsync(_factory);

        var first = await client.RefreshAsync();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie1 = AuthHelpers.RefreshCookieFrom(first);
        var second = await client.RefreshAsync();
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var cookie2 = AuthHelpers.RefreshCookieFrom(second);

        Assert.NotNull(cookie1);
        Assert.NotEqual(cookie1, cookie2);
        Assert.False(string.IsNullOrEmpty((await second.BodyAsync<AuthResponse>()).Data!.AccessToken));
    }

    [Fact]
    public async Task Refresh_reuse_of_a_rotated_token_revokes_the_whole_family()
    {
        var client = _factory.CreateHttpsClient();
        var signIn = await client.PostAsJsonAsync("/api/auth/login", new { email = (await client.SignUpAsync(_factory)).User.Email, password = AuthHelpers.Password });
        var stolen = AuthHelpers.RefreshCookieFrom(signIn)!;

        // The real user refreshes: the stolen token is now rotated.
        Assert.Equal(HttpStatusCode.OK, (await client.RefreshAsync()).StatusCode);

        // The attacker replays it: rejected, and the family (including the user's new token) is revoked.
        var attacker = _factory.CreateHttpsClient(handleCookies: false);
        using var replay = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        replay.Headers.Add("X-KV-Client", "web");
        replay.Headers.Add("Cookie", $"__Host-kv_refresh={stolen}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.SendAsync(replay)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.RefreshAsync()).StatusCode);
    }

    [Fact]
    public async Task Refresh_without_cookie_is_401_and_without_client_header_is_400()
    {
        var anonymous = _factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.RefreshAsync()).StatusCode);

        var client = _factory.CreateHttpsClient();
        await client.SignUpAsync(_factory);
        var noHeader = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_session_and_clears_the_cookie()
    {
        var client = _factory.CreateHttpsClient();
        var signIn = await client.PostAsJsonAsync("/api/auth/login", new { email = (await client.SignUpAsync(_factory)).User.Email, password = AuthHelpers.Password });
        var token = AuthHelpers.RefreshCookieFrom(signIn)!;

        var logout = await client.LogoutAsync();
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal("", AuthHelpers.RefreshCookieFrom(logout));

        using var replay = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        replay.Headers.Add("X-KV-Client", "web");
        replay.Headers.Add("Cookie", $"__Host-kv_refresh={token}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateHttpsClient(handleCookies: false).SendAsync(replay)).StatusCode);
    }

    // ---- forgot / reset ----

    [Fact]
    public async Task Forgot_password_gives_the_same_reply_for_known_and_unknown_emails()
    {
        var email = AuthHelpers.NewEmail();
        await _factory.CreateHttpsClient().SignUpAsync(_factory, email);
        var client = _factory.CreateHttpsClient();

        var known = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        var unknown = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = AuthHelpers.NewEmail() });

        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal((await known.BodyAsync<GenericAuthMessage>()).Data!.Message, (await unknown.BodyAsync<GenericAuthMessage>()).Data!.Message);
        Assert.Matches("^[0-9]{6}$", _factory.LatestReset(email));
    }

    [Fact]
    public async Task Reset_password_changes_the_password_and_signs_out_every_session()
    {
        var email = AuthHelpers.NewEmail();
        var device = _factory.CreateHttpsClient();
        await device.SignUpAsync(_factory, email);

        var client = _factory.CreateHttpsClient();
        await client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        var reset = await client.PostAsJsonAsync("/api/auth/reset-password", new { email, code = _factory.LatestReset(email), newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await device.RefreshAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/auth/login", new { email, password = AuthHelpers.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", new { email, password = "a brand new passphrase" })).StatusCode);
    }

    [Fact]
    public async Task Reset_password_with_a_wrong_code_fails_generically()
    {
        var email = AuthHelpers.NewEmail();
        await _factory.CreateHttpsClient().SignUpAsync(_factory, email);
        var client = _factory.CreateHttpsClient();
        await client.PostAsJsonAsync("/api/auth/forgot-password", new { email });
        var code = _factory.LatestReset(email)!;
        var response = await client.PostAsJsonAsync("/api/auth/reset-password", new { email, code = code == "123456" ? "654321" : "123456", newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var unknown = await client.PostAsJsonAsync("/api/auth/reset-password", new { email = AuthHelpers.NewEmail(), code = "123456", newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal((await response.BodyAsync<object>()).Errors, (await unknown.BodyAsync<object>()).Errors);
    }

    // ---- me / profile (access control) ----

    [Fact]
    public async Task Me_requires_a_valid_token()
    {
        var client = _factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetWithTokenAsync("/api/auth/me", "not-a-token")).StatusCode);

        var session = await client.SignUpAsync(_factory);
        var me = await client.GetWithTokenAsync("/api/auth/me", session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(session.User.Id, (await me.BodyAsync<UserDto>()).Data!.Id);
    }

    [Fact]
    public async Task Access_token_signed_with_another_key_is_rejected()
    {
        // A token for a real user id, but forged with the wrong secret.
        var session = await _factory.CreateHttpsClient().SignUpAsync(_factory);
        var forged = ForgeToken(session.User.Id, "a-completely-different-secret-0123456789-abcdef");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateHttpsClient().GetWithTokenAsync("/api/auth/me", forged)).StatusCode);
    }

    [Fact]
    public async Task Profile_update_only_changes_the_callers_own_account()
    {
        var a = _factory.CreateHttpsClient();
        var sessionA = await a.SignUpAsync(_factory);
        var b = _factory.CreateHttpsClient();
        var sessionB = await b.SignUpAsync(_factory);
        var handle = AuthHelpers.NewHandle();

        var update = await a.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", sessionA.AccessToken,
            new { handle, userType = "Creator", games = new[] { "CS2", "FC 26" }, city = "Lagos", completeOnboarding = true });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var dto = (await update.BodyAsync<UserDto>()).Data!;
        Assert.Equal(handle, dto.Handle);
        Assert.Equal("Creator", dto.UserType);
        Assert.True(dto.Onboarded);
        Assert.Equal(new[] { "CS2", "FC 26" }, dto.Games);

        var meB = (await (await b.GetWithTokenAsync("/api/auth/me", sessionB.AccessToken)).BodyAsync<UserDto>()).Data!;
        Assert.Null(meB.Handle);
        Assert.False(meB.Onboarded);

        var taken = await b.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", sessionB.AccessToken, new { handle });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateHttpsClient().PatchAsJsonAsync("/api/users/me", new { handle = "anon_user" })).StatusCode);
    }

    [Fact]
    public async Task Brand_profile_requires_a_company_name()
    {
        var client = _factory.CreateHttpsClient();
        var session = await client.SignUpAsync(_factory);
        var noCompany = await client.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", session.AccessToken, new { userType = "Brand" });
        Assert.Equal(HttpStatusCode.BadRequest, noCompany.StatusCode);
        var withCompany = await client.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", session.AccessToken, new { userType = "Brand", companyName = "Acme" });
        Assert.Equal(HttpStatusCode.OK, withCompany.StatusCode);
    }

    internal static string ForgeToken(Guid userId, string secret)
    {
        var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(secret));
        return new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity(new[]
            {
                new System.Security.Claims.Claim("sub", userId.ToString()),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Admin"),
            }),
            Issuer = "https://api.kultvibe.com",
            Audience = "https://kultvibe.com",
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256),
        });
    }
}
