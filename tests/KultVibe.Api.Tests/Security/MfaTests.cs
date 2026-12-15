using System.Net;
using System.Net.Http.Json;
using System.Text;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Identity;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

public class TotpTests
{
    [Fact]
    public void Matches_the_rfc6238_sha1_test_vector()
    {
        // RFC 6238 Appendix B: secret "12345678901234567890", T = 59 s → 94287082 (we use the last 6 digits).
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", Totp.Code(secret, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(59))));
        Assert.Equal(secret, Base32.Decode(Base32.Encode(secret)));
    }

    [Fact]
    public void Rejects_reused_steps_and_codes_outside_one_step_of_drift()
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        var now = DateTimeOffset.FromUnixTimeSeconds(1_000_000_000);
        var step = Totp.StepAt(now);
        Assert.Equal(step, Totp.Match(secret, Totp.Code(secret, step), now, 0));
        Assert.Equal(step - 1, Totp.Match(secret, Totp.Code(secret, step - 1), now, 0));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step - 2), now, 0));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step), now, lastUsedStep: step));
        Assert.Null(Totp.Match(secret, "12345", now, 0));
    }
}

/// <summary>Admin MFA end to end. Each test moves the clock or makes the first admin, so each has its own factory.</summary>
public class MfaTests
{
    private static async Task<(KultVibeApiFactory F, HttpClient Client, TestPlayer Player, string Token)> BootstrappedAdminWithoutMfaAsync()
    {
        var f = new KultVibeApiFactory();
        var player = await f.CreatePlayerAsync();
        var client = f.CreateHttpsClient();
        using (var bootstrap = new HttpRequestMessage(HttpMethod.Post, "/api/admin/bootstrap") { Content = JsonContent.Create(new { email = player.Email }) })
        {
            bootstrap.Headers.Authorization = Phase2Helpers.Basic();
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(bootstrap)).StatusCode);
        }
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = player.Email, password = AuthHelpers.Password });
        var session = (await login.BodyAsync<AuthResponse>()).Data!;
        Assert.True(session.User.MfaRequired);
        return (f, client, player, session.AccessToken);
    }

    [Fact]
    public async Task Bootstrapped_admin_must_enrol_before_any_admin_endpoint_works()
    {
        var (f, client, _, token) = await BootstrappedAdminWithoutMfaAsync();
        using var _f = f;
        var denied = await client.GetWithTokenAsync("/api/admin/users", token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("MfaRequired", (await denied.BodyAsync<object>()).Errors!);
        // Basic credentials stopped working the moment an admin existed.
        using var basic = new HttpRequestMessage(HttpMethod.Get, "/api/admin/users");
        basic.Headers.Authorization = Phase2Helpers.Basic();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(basic)).StatusCode);

        var status = await client.GetWithTokenAsync("/api/auth/mfa", token);
        var s = (await status.BodyAsync<MfaStatusDto>()).Data!;
        Assert.True(s.Required);
        Assert.False(s.Enabled);

        var enrol = (await (await client.SendWithTokenAsync(HttpMethod.Post, "/api/auth/mfa/enroll", token)).BodyAsync<MfaEnrolmentDto>()).Data!;
        Assert.StartsWith("otpauth://totp/KultVibe", enrol.OtpauthUri);
        Assert.StartsWith("<svg", enrol.QrSvg.TrimStart().Replace("<?xml version=\"1.0\" encoding=\"UTF-8\"?>", string.Empty).TrimStart());
        var secret = enrol.Secret.Replace(" ", string.Empty);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.MfaPostAsync("/api/auth/mfa/enroll/confirm", token, "000000")).StatusCode);
        var confirm = await client.MfaPostAsync("/api/auth/mfa/enroll/confirm", token, Phase2Helpers.TotpNow(f, secret));
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        var result = (await confirm.BodyAsync<MfaSessionResponse>()).Data!;
        Assert.Equal(10, result.RecoveryCodes.Length);
        Assert.Equal(10, result.RecoveryCodes.Distinct().Count());

        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/users", result.Session.AccessToken)).StatusCode);
        // The pre-MFA token is still not enough.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetWithTokenAsync("/api/admin/users", token)).StatusCode);

        // At rest: the secret is encrypted and recovery codes are hashed.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.UserMfa.AsNoTracking().SingleAsync();
        Assert.DoesNotContain(secret, row.SecretEncrypted!);
        var hashes = await db.MfaRecoveryCodes.AsNoTracking().Select(c => c.CodeHash).ToListAsync();
        Assert.Equal(10, hashes.Count);
        Assert.DoesNotContain(hashes, h => result.RecoveryCodes.Any(c => h.Contains(c.Replace("-", string.Empty), StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task Mfa_lasts_12_hours_then_a_fresh_code_is_needed_and_codes_never_replay()
    {
        var (f, client, _, token) = await BootstrappedAdminWithoutMfaAsync();
        using var _f = f;
        var (mfaToken, secret) = await client.EnrolMfaAsync(f, token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/users", mfaToken)).StatusCode);

        // Same 30-second step: the code that confirmed enrolment cannot be used again.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.MfaPostAsync("/api/auth/mfa/verify", mfaToken, Phase2Helpers.TotpNow(f, secret))).StatusCode);

        f.Clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1));
        var refreshed = (await (await client.RefreshAsync()).BodyAsync<AuthResponse>()).Data!;
        var stale = await client.GetWithTokenAsync("/api/admin/users", refreshed.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
        Assert.Contains("MfaRequired", (await stale.BodyAsync<object>()).Errors!);

        var verify = await client.MfaPostAsync("/api/auth/mfa/verify", refreshed.AccessToken, Phase2Helpers.TotpNow(f, secret));
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var fresh = (await verify.BodyAsync<MfaSessionResponse>()).Data!.Session.AccessToken;
        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/users", fresh)).StatusCode);
        // A refresh keeps the MFA time (it is stamped on the refresh-token family).
        var again = (await (await client.RefreshAsync()).BodyAsync<AuthResponse>()).Data!;
        Assert.Equal(HttpStatusCode.OK, (await client.GetWithTokenAsync("/api/admin/users", again.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Recovery_codes_work_once_and_wrong_codes_are_throttled()
    {
        var (f, client, _, token) = await BootstrappedAdminWithoutMfaAsync();
        using var _f = f;
        var enrol = (await (await client.SendWithTokenAsync(HttpMethod.Post, "/api/auth/mfa/enroll", token)).BodyAsync<MfaEnrolmentDto>()).Data!;
        var confirm = await client.MfaPostAsync("/api/auth/mfa/enroll/confirm", token, Phase2Helpers.TotpNow(f, enrol.Secret.Replace(" ", string.Empty)));
        var codes = (await confirm.BodyAsync<MfaSessionResponse>()).Data!.RecoveryCodes;

        Assert.Equal(HttpStatusCode.OK, (await client.MfaPostAsync("/api/auth/mfa/verify", token, codes[0].ToUpperInvariant())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.MfaPostAsync("/api/auth/mfa/verify", token, codes[0])).StatusCode);
        var status = (await (await client.GetWithTokenAsync("/api/auth/mfa", token)).BodyAsync<MfaStatusDto>()).Data!;
        Assert.Equal(9, status.RecoveryCodesLeft);

        // Five bad codes in 15 minutes, then 429 even for a good one.
        for (var i = 0; i < 4; i++) await client.MfaPostAsync("/api/auth/mfa/verify", token, "111111");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.MfaPostAsync("/api/auth/mfa/verify", token, codes[1])).StatusCode);
    }

    [Fact]
    public async Task Mfa_endpoints_need_a_session_and_the_anti_forgery_header()
    {
        using var f = new KultVibeApiFactory();
        var client = f.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/mfa/enroll", null)).StatusCode);
        var player = await f.CreatePlayerAsync();
        var noHeader = await client.SendWithTokenAsync(HttpMethod.Post, "/api/auth/mfa/verify", player.Token, new { code = "123456" });
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
        // A regular player can see their status (not required) but nothing more.
        var status = (await (await client.GetWithTokenAsync("/api/auth/mfa", player.Token)).BodyAsync<MfaStatusDto>()).Data!;
        Assert.False(status.Required);
    }
}
