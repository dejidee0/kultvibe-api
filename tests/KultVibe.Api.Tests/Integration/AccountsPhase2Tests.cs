using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Admin;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Founding Members (D13 / ENG-07): own databases, because numbering depends on everything before it.</summary>
public class FoundingMemberTests
{
    private static async Task<UserDto> MeAsync(KultVibeApiFactory f, TestPlayer p)
        => await f.Send(HttpMethod.Get, "/api/auth/me", p.Token).DataAsync<UserDto>();

    [Fact]
    public async Task Waitlist_emails_always_qualify_and_others_only_within_the_limit()
    {
        using var f = new KultVibeApiFactory();
        var admin = await f.CreateAdminAsync();
        Assert.Equal(1, (await MeAsync(f, admin)).FoundingNumber);

        var settings = await f.Send(HttpMethod.Get, "/api/admin/settings/founding-members", admin.Token).DataAsync<FoundingSettingsDto>();
        Assert.Equal(1000, settings.Limit);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Send(HttpMethod.Put, "/api/admin/settings/founding-members", admin.Token, new { limit = -1 })).StatusCode);
        await f.Send(HttpMethod.Put, "/api/admin/settings/founding-members", admin.Token, new { limit = 2 }).DataAsync<FoundingSettingsDto>();

        var second = await f.CreatePlayerAsync();
        var third = await f.CreatePlayerAsync();
        Assert.True((await MeAsync(f, second)).IsFoundingMember);
        Assert.Equal(2, (await MeAsync(f, second)).FoundingNumber);
        Assert.False((await MeAsync(f, third)).IsFoundingMember);
        Assert.Null((await MeAsync(f, third)).FoundingNumber);

        // Past the limit, a waitlist email still becomes a Founding Member, with the next number.
        var waitlistEmail = AuthHelpers.NewEmail();
        var join = await f.CreateHttpsClient().PostAsJsonAsync("/api/waitlist", new { fullName = "Early Bird", email = waitlistEmail });
        Assert.Equal(HttpStatusCode.Created, join.StatusCode);
        var early = await f.CreatePlayerAsync(email: waitlistEmail);
        var me = await MeAsync(f, early);
        Assert.True(me.IsFoundingMember);
        Assert.Equal(3, me.FoundingNumber);

        // The badge is public; the admin audit records the setting change.
        var profile = await f.Send(HttpMethod.Get, $"/api/players/{early.Handle}").DataAsync<PublicProfileDto>();
        Assert.True(profile.IsFoundingMember);
        Assert.Equal(3, profile.FoundingNumber);
        var audit = await f.Send(HttpMethod.Get, "/api/admin/audit", admin.Token).DataAsync<PagedResult<AuditLogDto>>();
        Assert.Contains(audit.Items, a => a.Action == "settings.founding.limit");
        settings = await f.Send(HttpMethod.Get, "/api/admin/settings/founding-members", admin.Token).DataAsync<FoundingSettingsDto>();
        Assert.Equal(3, settings.Assigned);
        Assert.Equal(1, settings.FromWaitlist);
    }

    [Fact]
    public async Task Concurrent_verifications_get_unique_sequential_numbers_and_assignment_is_idempotent()
    {
        using var f = new KultVibeApiFactory();
        var players = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => f.CreatePlayerAsync()));
        var numbers = new List<int>();
        foreach (var p in players) numbers.Add((await MeAsync(f, p)).FoundingNumber!.Value);
        Assert.Equal(Enumerable.Range(1, 10), numbers.OrderBy(n => n));

        // Running the hook again (for example a password reset or a second sign-in path) changes nothing.
        using var scope = f.Services.CreateScope();
        var lifecycle = scope.ServiceProvider.GetRequiredService<IAccountLifecycle>();
        await Task.WhenAll(players.Take(3).Select(async p =>
        {
            using var s = f.Services.CreateScope();
            await s.ServiceProvider.GetRequiredService<IAccountLifecycle>().OnVerifiedAsync(p.Id);
        }));
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(10, await db.Users.CountAsync(u => u.FoundingNumber != null));
        Assert.Equal(10, await db.Users.Select(u => u.FoundingNumber).Distinct().CountAsync());
    }
}

/// <summary>Referrals, sources, profile fields, teams, notifications, search, export and deletion.</summary>
public class SocialFeatureTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public SocialFeatureTests(KultVibeApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Referral_code_converts_on_verification_and_sources_are_tracked()
    {
        var referrer = await _factory.CreatePlayerAsync();
        var mine = await _factory.Send(HttpMethod.Get, "/api/users/me/referrals", referrer.Token).DataAsync<ReferralSummaryDto>();
        Assert.Equal(8, mine.Code.Length);

        var friend = await _factory.CreatePlayerAsync(referralCode: mine.Code.ToLowerInvariant());
        mine = await _factory.Send(HttpMethod.Get, "/api/users/me/referrals", referrer.Token).DataAsync<ReferralSummaryDto>();
        Assert.Equal(1, mine.Signups);
        Assert.Equal(1, mine.Converted);
        Assert.Equal("Pending", mine.RewardStatus);
        Assert.Contains(mine.Recent, r => r.Handle == friend.Handle && r.Converted);

        var recruiters = await _factory.Send(HttpMethod.Get, "/api/leaderboards/recruiters").DataAsync<PagedResult<RecruiterDto>>();
        Assert.Contains(recruiters.Items, r => r.Player.Handle == referrer.Handle && r.Converted == 1);
        var notes = await _factory.Send(HttpMethod.Get, "/api/notifications", referrer.Token).DataAsync<PagedResult<NotificationDto>>();
        Assert.Contains(notes.Items, n => n.Type == "Referral");

        // Waitlist: own code in the response; ?ref= tags and member codes become sources.
        var client = _factory.CreateHttpsClient();
        var tagged = await client.PostAsJsonAsync("/api/waitlist", new { fullName = "Insta Fan", email = AuthHelpers.NewEmail(), referralCode = "Instagram" });
        Assert.Equal(HttpStatusCode.Created, tagged.StatusCode);
        var body = await tagged.BodyAsync<KultVibe.Application.DTOs.Waitlist.WaitlistSignupResponse>();
        Assert.Equal(8, body.Data!.ReferralCode!.Length);
        var referred = await client.PostAsJsonAsync("/api/waitlist", new { fullName = "Friend Of", email = AuthHelpers.NewEmail(), referralCode = mine.Code });
        Assert.Equal(HttpStatusCode.Created, referred.StatusCode);
        var direct = await client.PostAsJsonAsync("/api/waitlist", new { fullName = "Just Me", email = AuthHelpers.NewEmail() });
        Assert.Equal(HttpStatusCode.Created, direct.StatusCode);

        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/signups/sources"))
        {
            request.Headers.Authorization = Phase2Helpers.Basic();
            var sources = (await (await _factory.CreateHttpsClient().SendAsync(request)).BodyAsync<SourceBreakdownRowDto[]>()).Data!;
            Assert.Equal(1, sources.Single(s => s.Source == "instagram").WaitlistSignups);
            Assert.True(sources.Single(s => s.Source == "referral").WaitlistSignups >= 1);
            Assert.True(sources.Single(s => s.Source == "referral").VerifiedAccounts >= 1);
            Assert.True(sources.Single(s => s.Source == "direct").WaitlistSignups >= 1);
        }
    }

    [Fact]
    public async Task Profile_fields_are_validated_and_public()
    {
        var p = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Patch, "/api/users/me", p.Token, new { city = "Kano" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Patch, "/api/users/me", p.Token, new { region = "Mars" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Patch, "/api/users/me", p.Token, new { bio = new string('x', 281) })).StatusCode);
        var me = await _factory.Send(HttpMethod.Patch, "/api/users/me", p.Token, new { city = "port harcourt", region = "south south", bio = "Clutch or nothing.", mainGame = "EA FC" }).DataAsync<UserDto>();
        Assert.Equal("Port Harcourt", me.City);
        Assert.Equal("South South", me.Region);
        var profile = await _factory.Send(HttpMethod.Get, $"/api/players/{p.Handle}").DataAsync<PublicProfileDto>();
        Assert.Equal("Clutch or nothing.", profile.Bio);
        Assert.Equal("EA FC", profile.MainGame);
        Assert.Equal("Gravel", profile.Overall.Tier);
    }

    [Fact]
    public async Task Teams_create_invite_accept_decline_and_leave()
    {
        var captain = await _factory.CreatePlayerAsync();
        var mate = await _factory.CreatePlayerAsync();
        var other = await _factory.CreatePlayerAsync();
        var teamName = $"Squad {Guid.NewGuid():N}"[..20];
        var team = await _factory.Send(HttpMethod.Post, "/api/teams", captain.Token, new { name = teamName, tag = "SQD", game = "EA FC" }).DataAsync<TeamDto>(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, "/api/teams", other.Token, new { name = teamName.ToUpperInvariant() })).StatusCode);

        var invite = await _factory.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", captain.Token, new { handle = "@" + mate.Handle }).DataAsync<TeamInviteDto>(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", captain.Token, new { handle = mate.Handle })).StatusCode);
        // Not on the team yet: same 404 as a team that does not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", mate.Token, new { handle = other.Handle })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Post, $"/api/team-invites/{invite.Id}/accept", other.Token)).StatusCode);

        var invites = await _factory.Send(HttpMethod.Get, "/api/users/me/team-invites", mate.Token).DataAsync<TeamInviteDto[]>();
        Assert.Equal(invite.Id, invites.Single().Id);
        team = await _factory.Send(HttpMethod.Post, $"/api/team-invites/{invite.Id}/accept", mate.Token).DataAsync<TeamDto>();
        Assert.Equal(2, team.Members.Length);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, $"/api/team-invites/{invite.Id}/decline", mate.Token)).StatusCode);

        var second = await _factory.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", captain.Token, new { handle = other.Handle }).DataAsync<TeamInviteDto>(HttpStatusCode.Created);
        team = await _factory.Send(HttpMethod.Post, $"/api/team-invites/{second.Id}/decline", other.Token).DataAsync<TeamDto>();
        Assert.Equal(2, team.Members.Length);

        // The captain leaves: the longest-serving member becomes captain.
        await _factory.Send(HttpMethod.Post, $"/api/teams/{team.Id}/leave", captain.Token).DataAsync<object>();
        team = await _factory.Send(HttpMethod.Get, $"/api/teams/{team.Id}", mate.Token).DataAsync<TeamDto>();
        Assert.Equal("Captain", team.Members.Single().Role);
        Assert.Single(await _factory.Send(HttpMethod.Get, "/api/users/me/teams", mate.Token).DataAsync<TeamSummaryDto[]>());
    }

    [Fact]
    public async Task Notifications_read_unread_delete_and_clear()
    {
        var p = await _factory.CreatePlayerAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var n = scope.ServiceProvider.GetRequiredService<INotificationService>();
            for (var i = 0; i < 3; i++) await n.NotifyAsync(p.Id, "Test", $"Hello {i}", null, null);
        }
        Assert.Equal(3, (await _factory.Send(HttpMethod.Get, "/api/notifications/unread-count", p.Token).DataAsync<UnreadCountDto>()).Unread);
        var list = await _factory.Send(HttpMethod.Get, "/api/notifications", p.Token).DataAsync<PagedResult<NotificationDto>>();
        await _factory.Send(HttpMethod.Post, $"/api/notifications/{list.Items[0].Id}/read", p.Token).DataAsync<object>();
        Assert.Equal(2, (await _factory.Send(HttpMethod.Get, "/api/notifications/unread-count", p.Token).DataAsync<UnreadCountDto>()).Unread);
        Assert.Equal(2, (await _factory.Send(HttpMethod.Get, "/api/notifications?unreadOnly=true", p.Token).DataAsync<PagedResult<NotificationDto>>()).Total);

        // Another user's notification is invisible.
        var stranger = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Post, $"/api/notifications/{list.Items[1].Id}/read", stranger.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Delete, $"/api/notifications/{list.Items[1].Id}", stranger.Token)).StatusCode);

        await _factory.Send(HttpMethod.Post, "/api/notifications/read-all", p.Token).DataAsync<object>();
        Assert.Equal(0, (await _factory.Send(HttpMethod.Get, "/api/notifications/unread-count", p.Token).DataAsync<UnreadCountDto>()).Unread);
        await _factory.Send(HttpMethod.Delete, $"/api/notifications/{list.Items[0].Id}", p.Token).DataAsync<object>();
        Assert.Equal(2, (await _factory.Send(HttpMethod.Get, "/api/notifications", p.Token).DataAsync<PagedResult<NotificationDto>>()).Total);
        await _factory.Send(HttpMethod.Delete, "/api/notifications", p.Token).DataAsync<object>();
        Assert.Equal(0, (await _factory.Send(HttpMethod.Get, "/api/notifications", p.Token).DataAsync<PagedResult<NotificationDto>>()).Total);
    }

    [Fact]
    public async Task Search_finds_players_by_handle_fragment()
    {
        var p = await _factory.CreatePlayerAsync();
        var result = await _factory.Send(HttpMethod.Get, $"/api/search?q={p.Handle[2..8]}&type=players").DataAsync<SearchResultDto>();
        Assert.Contains(result.Players, x => x.Handle == p.Handle);
        Assert.Empty(result.Tournaments);
        var wildcard = await _factory.Send(HttpMethod.Get, "/api/search?q=%25%25").DataAsync<SearchResultDto>();
        Assert.Empty(wildcard.Players);
    }

    [Fact]
    public async Task Export_then_delete_anonymises_the_account()
    {
        var p = await _factory.CreatePlayerAsync();
        var export = await (await _factory.Send(HttpMethod.Get, "/api/users/me/export", p.Token)).Content.ReadAsStringAsync();
        Assert.Contains(p.Email, export);
        Assert.Contains(p.Handle, export);

        Assert.Equal(HttpStatusCode.OK, (await _factory.Send(HttpMethod.Delete, "/api/users/me", p.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.Send(HttpMethod.Get, "/api/auth/me", p.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Get, $"/api/players/{p.Handle}")).StatusCode);
        var login = await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email = p.Email, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == p.Id);
        Assert.NotNull(row.DeletedAt);
        Assert.DoesNotContain(p.Email, row.Email);
        Assert.Null(row.Handle);
        Assert.Null(row.PasswordHash);
    }
}

/// <summary>Phone OTP (flag on, fake SMS) and the Termii delivery webhook.</summary>
public class PhoneAndWebhookTests : IClassFixture<PhoneAndWebhookTests.PhoneFactory>
{
    public const string WebhookSecret = "test-webhook-secret";

    public sealed class PhoneFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:PhoneVerification"] = "true",
            // Required for startup when the flag is on; .test never resolves and the sender is replaced by a fake.
            ["Termii:ApiKey"] = "test-key",
            ["Termii:BaseUrl"] = "https://termii.test",
            ["Termii:SenderId"] = "KultVibe",
            ["Termii:WebhookSecret"] = WebhookSecret,
        };
    }

    private readonly PhoneFactory _factory;
    public PhoneAndWebhookTests(PhoneFactory factory) => _factory = factory;

    private static string NewPhone() => "23480" + Random.Shared.Next(10000000, 99999999);

    [Fact]
    public async Task Phone_code_rules_match_email_codes()
    {
        var p = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = "12345" })).StatusCode);

        var phone = NewPhone();
        Assert.Equal(HttpStatusCode.Accepted, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = "0" + phone[3..] })).StatusCode);
        var (code, _) = _factory.Sms.Latest(phone)!.Value;
        Assert.Equal(6, code.Length);
        // One send per minute per number.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone = "+" + phone })).StatusCode);

        // Five wrong guesses burn the code, even if the sixth is right.
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code = wrong })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code })).StatusCode);

        // A fresh code works and is single-use. (A second number avoids the one-minute cooldown without
        // moving this shared factory's clock, which would make newly issued tokens not yet valid.)
        phone = NewPhone();
        await _factory.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone }).DataAsync<GenericAuthMessage>(HttpStatusCode.Accepted);
        var fresh = _factory.Sms.Latest(phone)!.Value.Code;
        var me = await _factory.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code = fresh }).DataAsync<UserDto>();
        Assert.True(me.PhoneVerified);
        Assert.Equal(phone[..^3] + "***", me.PhoneMasked);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code = fresh })).StatusCode);

        // The number now belongs to this account.
        var q = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone", q.Token, new { phone })).StatusCode);
    }

    [Fact]
    public async Task Phone_codes_expire_after_ten_minutes()
    {
        using var f = new PhoneFactory();
        var p = await f.CreatePlayerAsync();
        var phone = NewPhone();
        await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone }).DataAsync<GenericAuthMessage>(HttpStatusCode.Accepted);
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        var code = f.Sms.Latest(phone)!.Value.Code;
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code })).StatusCode);
    }

    [Fact]
    public async Task With_phone_verification_on_founding_waits_for_the_phone()
    {
        using var f = new PhoneFactory();
        var p = await f.CreatePlayerAsync();
        Assert.False((await f.Send(HttpMethod.Get, "/api/auth/me", p.Token).DataAsync<UserDto>()).IsFoundingMember);
        var phone = NewPhone();
        await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone }).DataAsync<GenericAuthMessage>(HttpStatusCode.Accepted);
        var me = await f.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code = f.Sms.Latest(phone)!.Value.Code }).DataAsync<UserDto>();
        Assert.True(me.IsFoundingMember);
        Assert.Equal(1, me.FoundingNumber);
    }

    private async Task<HttpResponseMessage> PostWebhookAsync(string body, string? signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/termii") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (signature is not null) request.Headers.Add("X-Termii-Signature", signature);
        return await _factory.CreateHttpsClient().SendAsync(request);
    }

    private static string Sign(string body, bool base64 = false)
    {
        var mac = HMACSHA512.HashData(Encoding.UTF8.GetBytes(WebhookSecret), Encoding.UTF8.GetBytes(body));
        return base64 ? Convert.ToBase64String(mac) : Convert.ToHexString(mac).ToLowerInvariant();
    }

    [Fact]
    public async Task Webhook_rejects_missing_or_bad_signatures_and_is_idempotent()
    {
        var p = await _factory.CreatePlayerAsync();
        var phone = NewPhone();
        await _factory.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone }).DataAsync<GenericAuthMessage>(HttpStatusCode.Accepted);
        var messageId = _factory.Sms.Latest(phone)!.Value.MessageId;

        var body = $$"""{"type":"outbound","id":"evt-1","message_id":"{{messageId}}","receiver":"{{phone}}","sender":"KultVibe","message":"x","sent_at":"2026-12-03 10:00:00","cost":"4","status":"DELIVERED","channel":"dnd"}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostWebhookAsync(body, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostWebhookAsync(body, "not-a-signature")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostWebhookAsync(body, Sign(body + " "))).StatusCode);

        var first = await PostWebhookAsync(body, Sign(body));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("Recorded", await first.Content.ReadAsStringAsync());
        var repeat = await PostWebhookAsync(body, Sign(body, base64: true));
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Contains("Already recorded", await repeat.Content.ReadAsStringAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var otp = await db.OtpCodes.AsNoTracking().SingleAsync(o => o.ProviderMessageId == messageId);
        Assert.Equal("DELIVERED", otp.DeliveryStatus);
        Assert.Equal(1, await db.SmsDeliveryEvents.CountAsync(e => e.MessageId == messageId));

        var malformed = "{\"status\":\"DELIVERED\"}";
        Assert.Equal(HttpStatusCode.BadRequest, (await PostWebhookAsync(malformed, Sign(malformed))).StatusCode);
    }
}
