using System.Net;
using KultVibe.Api.Tests.Infrastructure;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Who may call each new endpoint: anonymous, a signed-in user, an admin.</summary>
public class Phase2AccessTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public Phase2AccessTests(KultVibeApiFactory factory) => _factory = factory;

    public static readonly TheoryData<string, string> SignedInEndpoints = new()
    {
        { "GET", "/api/users/me/ranks" },
        { "GET", "/api/users/me/streak" },
        { "GET", "/api/users/me/matches" },
        { "GET", "/api/users/me/tournaments" },
        { "GET", "/api/users/me/achievements" },
        { "GET", "/api/users/me/referrals" },
        { "GET", "/api/users/me/teams" },
        { "GET", "/api/users/me/team-invites" },
        { "POST", "/api/users/me/avatar/signature" },
        { "PUT", "/api/users/me/avatar" },
        { "DELETE", "/api/users/me/avatar" },
        { "POST", "/api/users/me/phone" },
        { "POST", "/api/users/me/phone/verify" },
        { "GET", "/api/users/me/export" },
        { "DELETE", "/api/users/me" },
        { "GET", "/api/notifications" },
        { "GET", "/api/notifications/unread-count" },
        { "POST", "/api/notifications/read-all" },
        { "POST", "/api/notifications/00000000-0000-0000-0000-000000000001/read" },
        { "DELETE", "/api/notifications/00000000-0000-0000-0000-000000000001" },
        { "DELETE", "/api/notifications" },
        { "POST", "/api/teams" },
        { "GET", "/api/teams/00000000-0000-0000-0000-000000000001" },
        { "POST", "/api/teams/00000000-0000-0000-0000-000000000001/invites" },
        { "POST", "/api/teams/00000000-0000-0000-0000-000000000001/leave" },
        { "POST", "/api/team-invites/00000000-0000-0000-0000-000000000001/accept" },
        { "POST", "/api/team-invites/00000000-0000-0000-0000-000000000001/decline" },
        { "POST", "/api/tournaments/00000000-0000-0000-0000-000000000001/registration" },
        { "DELETE", "/api/tournaments/00000000-0000-0000-0000-000000000001/registration" },
    };

    public static readonly TheoryData<string, string> AdminEndpoints = new()
    {
        { "POST", "/api/admin/tournaments" },
        { "PUT", "/api/admin/tournaments/00000000-0000-0000-0000-000000000001" },
        { "POST", "/api/admin/matches" },
        { "POST", "/api/admin/matches/00000000-0000-0000-0000-000000000001/reverse" },
        { "GET", "/api/admin/matches" },
        { "GET", "/api/admin/users" },
        { "POST", "/api/admin/users/00000000-0000-0000-0000-000000000001/roles" },
        { "DELETE", "/api/admin/users/00000000-0000-0000-0000-000000000001/roles/Referee" },
        { "GET", "/api/admin/signups/sources" },
        { "GET", "/api/admin/settings/founding-members" },
        { "PUT", "/api/admin/settings/founding-members" },
        { "GET", "/api/admin/audit" },
        { "GET", "/api/admin/ai/budgets" },
        { "PUT", "/api/admin/ai/budgets/coach" },
    };

    public static readonly TheoryData<string> PublicEndpoints = new()
    {
        "/api/tournaments",
        "/api/leaderboards",
        "/api/leaderboards?scope=city&city=Lagos&period=weekly",
        "/api/leaderboards/cities",
        "/api/leaderboards/recruiters",
        "/api/leaderboards/tiers",
        "/api/search?q=ab",
    };

    [Theory]
    [MemberData(nameof(SignedInEndpoints))]
    public async Task Anonymous_callers_get_401_on_account_endpoints(string method, string url)
    {
        var response = await _factory.Send(new HttpMethod(method), url, body: method is "GET" or "DELETE" ? null : new { });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task Admin_endpoints_refuse_anonymous_and_normal_users(string method, string url)
    {
        var body = method is "GET" or "DELETE" ? null : new { };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.Send(new HttpMethod(method), url, body: body)).StatusCode);
        var user = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.Send(new HttpMethod(method), url, user.Token, body)).StatusCode);
    }

    [Theory]
    [MemberData(nameof(PublicEndpoints))]
    public async Task Public_endpoints_work_without_an_account(string url)
    {
        var response = await _factory.Send(HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_public_profile_is_404_and_bad_queries_are_400()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Get, "/api/players/nobody_here")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Get, $"/api/tournaments/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Get, "/api/search?q=a")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Get, "/api/leaderboards?scope=city&city=Kano")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _factory.Send(HttpMethod.Get, "/api/leaderboards?period=yearly")).StatusCode);
    }

    [Fact]
    public async Task Signed_in_user_can_read_their_own_empty_state()
    {
        var user = await _factory.CreatePlayerAsync();
        var ranks = await _factory.Send(HttpMethod.Get, "/api/users/me/ranks", user.Token).DataAsync<KultVibe.Application.Compete.MyRanksDto>();
        Assert.Equal("Gravel", ranks.Overall.Tier);
        Assert.Equal(1000, ranks.Overall.Elo);
        Assert.Empty(ranks.Ratings);
        Assert.Equal(8, ranks.Tiers.Length);
        Assert.Equal(0, ranks.Streak.Current);
        var notes = await _factory.Send(HttpMethod.Get, "/api/notifications", user.Token).DataAsync<KultVibe.Shared.Wrappers.PagedResult<KultVibe.Application.Profiles.NotificationDto>>();
        Assert.Empty(notes.Items);
    }

    [Fact]
    public async Task Phone_verification_is_404_while_the_flag_is_off()
    {
        var user = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Send(HttpMethod.Post, "/api/users/me/phone", user.Token, new { phone = "08031234567" })).StatusCode);
        Assert.Empty(_factory.Sms.Sent);
    }

    [Fact]
    public async Task Avatar_upload_says_not_set_up_without_cloudinary_keys()
    {
        var user = await _factory.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _factory.Send(HttpMethod.Post, "/api/users/me/avatar/signature", user.Token)).StatusCode);
    }
}
