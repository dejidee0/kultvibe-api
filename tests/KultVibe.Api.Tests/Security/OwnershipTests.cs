using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Compete;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Api.Tests.Security;

/// <summary>
/// Every route that takes an {id}, {handle} or {userId} and writes, or reads something private:
/// anonymous → 401, wrong role → 403, someone else's resource → 404 (existence is not revealed),
/// owner (or admin) → success.
/// </summary>
public class OwnershipTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _f;
    public OwnershipTests(KultVibeApiFactory factory) => _f = factory;

    private async Task Status(HttpStatusCode expected, HttpMethod method, string url, string? token = null, object? body = null)
    {
        var response = await _f.Send(method, url, token, body);
        Assert.True(response.StatusCode == expected, $"{method} {url}: expected {(int)expected}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task Notifications_are_only_reachable_by_their_owner()
    {
        var captain = await _f.CreatePlayerAsync();
        var owner = await _f.CreatePlayerAsync();
        var stranger = await _f.CreatePlayerAsync();
        var team = await _f.Send(HttpMethod.Post, "/api/teams", captain.Token, new { name = "N" + Guid.NewGuid().ToString("N")[..8] }).DataAsync<TeamDto>(HttpStatusCode.Created);
        await _f.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", captain.Token, new { handle = owner.Handle }).DataAsync<TeamInviteDto>(HttpStatusCode.Created);
        var note = (await _f.Send(HttpMethod.Get, "/api/notifications", owner.Token).DataAsync<PagedResult<NotificationDto>>()).Items.First();

        foreach (var (method, url) in new[] { (HttpMethod.Post, $"/api/notifications/{note.Id}/read"), (HttpMethod.Delete, $"/api/notifications/{note.Id}") })
        {
            await Status(HttpStatusCode.Unauthorized, method, url);
            await Status(HttpStatusCode.NotFound, method, url, stranger.Token);
        }
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/notifications/{note.Id}/read", owner.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Delete, $"/api/notifications/{note.Id}", owner.Token);
    }

    [Fact]
    public async Task Teams_and_invites_check_membership_role_and_invitee()
    {
        var captain = await _f.CreatePlayerAsync();
        var mate = await _f.CreatePlayerAsync();
        var stranger = await _f.CreatePlayerAsync();
        var target = await _f.CreatePlayerAsync();
        var team = await _f.Send(HttpMethod.Post, "/api/teams", captain.Token, new { name = "T" + Guid.NewGuid().ToString("N")[..8] }).DataAsync<TeamDto>(HttpStatusCode.Created);
        var invite = await _f.Send(HttpMethod.Post, $"/api/teams/{team.Id}/invites", captain.Token, new { handle = mate.Handle }).DataAsync<TeamInviteDto>(HttpStatusCode.Created);

        // Accept / decline: only the invited player.
        foreach (var action in new[] { "accept", "decline" })
        {
            await Status(HttpStatusCode.Unauthorized, HttpMethod.Post, $"/api/team-invites/{invite.Id}/{action}");
            await Status(HttpStatusCode.NotFound, HttpMethod.Post, $"/api/team-invites/{invite.Id}/{action}", stranger.Token);
            await Status(HttpStatusCode.NotFound, HttpMethod.Post, $"/api/team-invites/{invite.Id}/{action}", captain.Token);
        }
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/team-invites/{invite.Id}/accept", mate.Token);

        // Invite: outsiders 404, members without the captain role 403, captain 201.
        var url = $"/api/teams/{team.Id}/invites";
        await Status(HttpStatusCode.Unauthorized, HttpMethod.Post, url, body: new { handle = target.Handle });
        await Status(HttpStatusCode.NotFound, HttpMethod.Post, url, stranger.Token, new { handle = target.Handle });
        await Status(HttpStatusCode.Forbidden, HttpMethod.Post, url, mate.Token, new { handle = target.Handle });
        await Status(HttpStatusCode.Created, HttpMethod.Post, url, captain.Token, new { handle = target.Handle });

        // Pending invites are private to the team; the roster is public.
        var asStranger = await _f.Send(HttpMethod.Get, $"/api/teams/{team.Id}", stranger.Token).DataAsync<TeamDto>();
        Assert.Empty(asStranger.PendingInvites);
        Assert.Equal(2, asStranger.Members.Length);
        Assert.Single((await _f.Send(HttpMethod.Get, $"/api/teams/{team.Id}", captain.Token).DataAsync<TeamDto>()).PendingInvites);

        // Leave: members only.
        await Status(HttpStatusCode.Unauthorized, HttpMethod.Post, $"/api/teams/{team.Id}/leave");
        await Status(HttpStatusCode.NotFound, HttpMethod.Post, $"/api/teams/{team.Id}/leave", stranger.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/teams/{team.Id}/leave", mate.Token);
    }

    [Fact]
    public async Task Tournament_registration_acts_only_on_the_callers_own_entry()
    {
        var admin = await _f.SharedAdminAsync();
        var player = await _f.CreatePlayerAsync();
        var other = await _f.CreatePlayerAsync();
        var t = await _f.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Phase2Helpers.TournamentBody()).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        var url = $"/api/tournaments/{t.Id}/registration";

        await Status(HttpStatusCode.Unauthorized, HttpMethod.Post, url);
        await Status(HttpStatusCode.Unauthorized, HttpMethod.Delete, url);
        await Status(HttpStatusCode.OK, HttpMethod.Post, url, player.Token);
        // Another player cannot withdraw someone else: they have no entry of their own to remove.
        await Status(HttpStatusCode.NotFound, HttpMethod.Delete, url, other.Token);
        Assert.True((await _f.Send(HttpMethod.Get, $"/api/tournaments/{t.Id}", player.Token).DataAsync<TournamentDetailDto>()).IsRegistered);
        await Status(HttpStatusCode.OK, HttpMethod.Delete, url, player.Token);
    }

    [Fact]
    public async Task Admin_routes_with_ids_reject_anonymous_and_non_admins()
    {
        var admin = await _f.SharedAdminAsync();
        var player = await _f.CreatePlayerAsync();
        var t = await _f.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Phase2Helpers.TournamentBody()).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        var id = t.Id;
        var routes = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, $"/api/admin/tournaments/{id}", null),
            (HttpMethod.Put, $"/api/admin/tournaments/{id}", Phase2Helpers.TournamentBody("Renamed")),
            (HttpMethod.Post, $"/api/admin/tournaments/{id}/places", new { firstHandle = player.Handle }),
            (HttpMethod.Get, $"/api/admin/tournaments/{id}/registrations.csv", null),
            (HttpMethod.Post, $"/api/admin/tournaments/{id}/sponsor-logo/signature", null),
            (HttpMethod.Put, $"/api/admin/tournaments/{id}/sponsor-logo", new { publicId = "x" }),
            (HttpMethod.Delete, $"/api/admin/tournaments/{id}/sponsor-logo", null),
            (HttpMethod.Post, $"/api/admin/matches/{Guid.NewGuid()}/reverse", new { reason = "test" }),
            (HttpMethod.Post, $"/api/admin/users/{player.Id}/roles", new { role = "Streamer" }),
            (HttpMethod.Delete, $"/api/admin/users/{player.Id}/roles/Streamer", null),
            (HttpMethod.Delete, $"/api/admin/waitlist/{Guid.NewGuid()}", null),
            (HttpMethod.Put, "/api/admin/ai/budgets/test-feature", new { monthlyLimitUsd = 1, enabled = false }),
        };
        foreach (var (method, url, body) in routes)
        {
            await Status(HttpStatusCode.Unauthorized, method, url, body: body);
            await Status(HttpStatusCode.Forbidden, method, url, player.Token, body);
            var asAdmin = await _f.Send(method, url, admin.Token, body);
            Assert.True(asAdmin.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden),
                $"{method} {url} as admin: {(int)asAdmin.StatusCode} {await asAdmin.Content.ReadAsStringAsync()}");
        }
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/admin/tournaments/{id}", admin.Token);
    }

    [Fact]
    public async Task Public_profile_by_handle_shows_no_private_fields()
    {
        var player = await _f.CreatePlayerAsync();
        var json = await (await _f.Send(HttpMethod.Get, $"/api/players/{player.Handle}")).Content.ReadAsStringAsync();
        Assert.Contains(player.Handle, json);
        Assert.DoesNotContain(player.Email, json);
        foreach (var field in new[] { "\"email\"", "\"phone", "passwordHash", "referralCode\":\"", "marketingConsent" })
            Assert.DoesNotContain(field, json, StringComparison.OrdinalIgnoreCase);
    }
}
