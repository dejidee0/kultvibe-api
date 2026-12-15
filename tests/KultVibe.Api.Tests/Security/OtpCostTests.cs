using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Api.Tests.Integration;
using KultVibe.Application.Admin;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Security;

/// <summary>B3: OTP cost protection. SMS only ever goes to the fake sender.</summary>
public class OtpCostTests
{
    [Theory]
    [InlineData("+2348031234567", "2348031234567")]
    [InlineData("08101234567", "2348101234567")]
    [InlineData("0902 123 4567", "2349021234567")]
    [InlineData("002347011234567", "2347011234567")]
    [InlineData("+447911123456", null)]     // UK mobile
    [InlineData("+12348031234567", null)]   // +1 with Nigerian-looking digits
    [InlineData("08001234567", null)]       // toll-free
    [InlineData("07001234567", null)]       // non-geographic
    [InlineData("09001234567", null)]       // premium
    [InlineData("02012345678", null)]       // Lagos landline
    [InlineData("0803123456", null)]        // too short
    public void Only_nigerian_mobile_numbers_are_accepted(string input, string? expected)
        => Assert.Equal(expected, PhoneNumbers.Normalise(input));

    private static string NewPhone() => "23481" + Random.Shared.Next(10000000, 99999999);

    [Fact]
    public async Task Daily_caps_per_number_and_per_account_hold_across_hours()
    {
        using var f = new PhoneAndWebhookTests.PhoneFactory();
        var p = await f.CreatePlayerAsync();
        // Ten codes a day per account: five this hour, five the next, then nothing more today.
        for (var hour = 0; hour < 2; hour++)
        {
            for (var i = 0; i < 5; i++)
                Assert.Equal(HttpStatusCode.Accepted, (await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = NewPhone() })).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = NewPhone() })).StatusCode);
            f.Clock.Advance(TimeSpan.FromMinutes(61));
            p = p with { Token = await RefreshAsync(f, p) };
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = NewPhone() })).StatusCode);
    }

    [Fact]
    public async Task Global_sms_cap_pauses_sms_and_alerts_admins_once()
    {
        using var f = new PhoneAndWebhookTests.PhoneFactory();
        var admin = await f.CreateAdminAsync();
        var saved = await f.Send(HttpMethod.Put, "/api/admin/settings/security", admin.Token, new { smsDailyCap = 2 }).DataAsync<SecuritySettingsDto>();
        Assert.Equal(2, saved.SmsDailyCap);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Send(HttpMethod.Put, "/api/admin/settings/security", admin.Token, new { smsDailyCap = -1 })).StatusCode);

        for (var i = 0; i < 2; i++)
        {
            var p = await f.CreatePlayerAsync();
            Assert.Equal(HttpStatusCode.Accepted, (await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = NewPhone() })).StatusCode);
        }
        var sentBefore = f.Sms.Sent.Count;
        for (var i = 0; i < 2; i++)
        {
            var p = await f.CreatePlayerAsync();
            var blocked = await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = NewPhone() });
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            Assert.Equal(PhoneVerificationService.SmsPausedMessage, (await blocked.BodyAsync<object>()).Message);
        }
        Assert.Equal(sentBefore, f.Sms.Sent.Count);
        Assert.Single(f.NotificationEmail.Sent, e => e.To == admin.Email && e.Subject.Contains("SMS daily cap reached"));
        Assert.Equal(2, (await f.Send(HttpMethod.Get, "/api/admin/settings/security", admin.Token).DataAsync<SecuritySettingsDto>()).SmsSentToday);

        // Players cannot read or change it.
        var player = await f.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Send(HttpMethod.Put, "/api/admin/settings/security", player.Token, new { smsDailyCap = 1000 })).StatusCode);
    }

    [Fact]
    public async Task Email_codes_are_capped_per_address_per_day()
    {
        using var f = new KultVibeApiFactory();
        var email = AuthHelpers.NewEmail();
        var client = f.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/auth/register", new { email, password = AuthHelpers.Password, userType = "Gamer", acceptTerms = true })).StatusCode);
        var sent = 1;
        // Hourly limits reset; the daily one (15 per address) does not.
        for (var hour = 0; hour < 6 && sent < 20; hour++)
        {
            for (var i = 0; i < 5; i++)
            {
                f.Clock.Advance(TimeSpan.FromSeconds(61));
                var r = await f.CreateHttpsClient().PostAsJsonAsync("/api/auth/resend-otp", new { email });
                Assert.Equal(HttpStatusCode.Accepted, r.StatusCode); // generic reply either way
            }
            f.Clock.Advance(TimeSpan.FromMinutes(61));
            sent = f.AuthEmail.Count(email);
        }
        Assert.Equal(15, f.AuthEmail.Count(email));
    }

    private static async Task<string> RefreshAsync(KultVibeApiFactory f, TestPlayer p)
    {
        // Access tokens last 15 minutes; after an hour sign in again.
        var login = await f.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email = p.Email, password = AuthHelpers.Password });
        return (await login.BodyAsync<AuthResponse>()).Data!.AccessToken;
    }
}
