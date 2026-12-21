using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Compete;

namespace KultVibe.Api.Tests.Security;

/// <summary>
/// Prompt 6 routes, same convention as <see cref="OwnershipTests"/>: anonymous → 401, wrong role → 403,
/// someone else's match, organisation or dispute → 404, the owner (or admin) → success.
/// </summary>
public class EngineOwnershipTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _f;
    public EngineOwnershipTests(KultVibeApiFactory factory) => _f = factory;

    private async Task Status(HttpStatusCode expected, HttpMethod method, string url, string? token = null, object? body = null)
    {
        var response = await _f.Send(method, url, token, body);
        Assert.True(response.StatusCode == expected, $"{method} {url}: expected {(int)expected}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task Match_room_evidence_and_submissions_belong_to_the_two_sides()
    {
        var admin = await _f.SharedAdminAsync();
        var (_, _, organiser, a, b, m) = await _f.LiveDuelAsync(admin);
        var stranger = await _f.CreatePlayerAsync();
        var submit = new { scoreFor = 2, scoreAgainst = 1, evidencePublicIds = new[] { $"kultvibe/evidence/{m.Id:N}/{stranger.Id:N}/x" } };
        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Get, $"/api/matches/{m.Id}", null), (HttpMethod.Post, $"/api/matches/{m.Id}/ready", null),
                     (HttpMethod.Post, $"/api/matches/{m.Id}/evidence/signature", null), (HttpMethod.Post, $"/api/matches/{m.Id}/result", submit),
                     (HttpMethod.Post, $"/api/matches/{m.Id}/dispute", new { reason = "They did not play the match at all." }),
                     (HttpMethod.Get, $"/api/matches/{m.Id}/evidence", null),
                 })
        {
            await Status(HttpStatusCode.Unauthorized, method, url, body: body);
            await Status(HttpStatusCode.NotFound, method, url, stranger.Token, body);
        }
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/matches/{m.Id}", a.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/matches/{m.Id}", organiser.Token);
        // Evidence ids must come from the submitter's own signed folder.
        var foreign = new { scoreFor = 2, scoreAgainst = 1, evidencePublicIds = new[] { $"kultvibe/evidence/{m.Id:N}/{b.Id:N}/x" } };
        await Status(HttpStatusCode.BadRequest, HttpMethod.Post, $"/api/matches/{m.Id}/result", a.Token, foreign);
        // A screenshot that fails the magic-byte check is refused.
        var sig = await _f.Send(HttpMethod.Post, $"/api/matches/{m.Id}/evidence/signature", a.Token).DataAsync<EvidenceUploadSignatureDto>();
        Assert.Equal("authenticated", sig.Type);
        _f.Evidence.Reject($"{sig.Folder}/{sig.PublicId}");
        await Status(HttpStatusCode.BadRequest, HttpMethod.Post, $"/api/matches/{m.Id}/result", a.Token,
            new { scoreFor = 2, scoreAgainst = 1, evidencePublicIds = new[] { $"{sig.Folder}/{sig.PublicId}" } });
        // Evidence links: the two sides only (not even the organiser).
        await _f.SubmitAsync(a, m.Id, 2, 1);
        Assert.Single(await _f.Send(HttpMethod.Get, $"/api/matches/{m.Id}/evidence", b.Token).DataAsync<EvidenceDto[]>());
        await Status(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/matches/{m.Id}/evidence", organiser.Token);
    }

    [Fact]
    public async Task Organisation_console_is_for_its_owner_and_tournament_admins_only()
    {
        var admin = await _f.SharedAdminAsync();
        var owner = await _f.CreatePlayerAsync();
        var caster = await _f.CreatePlayerAsync();
        var other = await _f.CreatePlayerAsync();
        var stranger = await _f.CreatePlayerAsync();
        var slug = await _f.ApprovedOrgAsync(owner, admin);
        var otherSlug = await _f.ApprovedOrgAsync(other, admin);
        await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/members", owner.Token, new { handle = caster.Handle, role = "Caster" }).DataAsync<OrgMemberDto[]>();
        var id = (await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments", owner.Token, EngineHelpers.OrgTournamentBody(_f)).DataAsync<ManageTournamentDto>(HttpStatusCode.Created)).Tournament.Id;

        // Draft: invisible to the public, visible to the people running it.
        await Status(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/tournaments/{id}/bracket");
        await Status(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/tournaments/{id}/bracket", stranger.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/tournaments/{id}/bracket", owner.Token);

        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Get, $"/api/orgs/{slug}/tournaments/{id}"), (HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/publish"),
                     (HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/go-live"), (HttpMethod.Get, $"/api/orgs/{slug}/analytics"),
                     (HttpMethod.Get, $"/api/orgs/{slug}/disputes"),
                 })
        {
            await Status(HttpStatusCode.Unauthorized, method, url);
            await Status(HttpStatusCode.NotFound, method, url, stranger.Token);
            await Status(HttpStatusCode.Forbidden, method, url, caster.Token);
        }
        // Another organisation's owner cannot reach this tournament through their own slug either.
        await Status(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/orgs/{otherSlug}/tournaments/{id}", other.Token);
        await Status(HttpStatusCode.NotFound, HttpMethod.Post, $"/api/orgs/{otherSlug}/tournaments/{id}/publish", other.Token);
        // Members: only the owner adds or removes.
        await Status(HttpStatusCode.Forbidden, HttpMethod.Post, $"/api/orgs/{slug}/members", caster.Token, new { handle = stranger.Handle, role = "Caster" });
        await Status(HttpStatusCode.NotFound, HttpMethod.Delete, $"/api/orgs/{slug}/members/{caster.Id}", stranger.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/orgs/{slug}", caster.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/publish", owner.Token);
        // Platform admins can run any organisation's tournament.
        await Status(HttpStatusCode.OK, HttpMethod.Get, $"/api/orgs/{slug}/tournaments/{id}", admin.Token);
    }

    [Fact]
    public async Task Pending_organisations_cannot_publish_and_admin_review_needs_the_admin_role()
    {
        var admin = await _f.SharedAdminAsync();
        var owner = await _f.CreatePlayerAsync();
        var slug = "p" + Guid.NewGuid().ToString("N")[..10];
        var org = await _f.Send(HttpMethod.Post, "/api/orgs", owner.Token, new { name = "Pending " + slug, slug, contactEmail = "org@example.com" }).DataAsync<OrganisationDto>(HttpStatusCode.Created);
        Assert.Equal("Pending", org.Status);
        var id = (await _f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments", owner.Token, EngineHelpers.OrgTournamentBody(_f)).DataAsync<ManageTournamentDto>(HttpStatusCode.Created)).Tournament.Id;
        await Status(HttpStatusCode.UnprocessableEntity, HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/publish", owner.Token);

        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Get, "/api/admin/organisations"), (HttpMethod.Post, $"/api/admin/organisations/{org.Id}/approve"),
                     (HttpMethod.Get, "/api/admin/referees"), (HttpMethod.Get, "/api/admin/disputes"),
                 })
        {
            await Status(HttpStatusCode.Unauthorized, method, url);
            await Status(HttpStatusCode.Forbidden, method, url, owner.Token);
        }
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/admin/organisations/{org.Id}/approve", admin.Token);
        await Status(HttpStatusCode.OK, HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{id}/publish", owner.Token);
    }

    [Fact]
    public async Task Referee_screens_need_the_role_and_respect_organisation_scope()
    {
        var admin = await _f.SharedAdminAsync();
        var (_, _, _, a, b, m) = await _f.LiveDuelAsync(admin);
        await _f.SubmitAsync(a, m.Id, 1, 0);
        await _f.SubmitAsync(b, m.Id, 1, 0);
        var player = await _f.CreatePlayerAsync();
        await Status(HttpStatusCode.Unauthorized, HttpMethod.Get, "/api/referee/queue");
        await Status(HttpStatusCode.Forbidden, HttpMethod.Get, "/api/referee/queue", player.Token);

        // A referee scoped to a different organisation does not see or reach this dispute.
        var elsewhereOwner = await _f.CreatePlayerAsync();
        var elsewhere = await _f.ApprovedOrgAsync(elsewhereOwner, admin);
        var elsewhereId = (await _f.Send(HttpMethod.Get, $"/api/orgs/{elsewhere}", elsewhereOwner.Token).DataAsync<OrgHomeDto>()).Organisation.Id;
        var scoped = await _f.RefereeAsync(admin, allOrganisations: false, organisationIds: new[] { elsewhereId });
        var queue = await _f.Send(HttpMethod.Get, "/api/referee/queue", scoped.Token).DataAsync<RefereeQueueDto>();
        Assert.DoesNotContain(queue.Items, d => d.MatchId == m.Id);
        var everywhere = await _f.RefereeAsync(admin);
        var row = (await _f.Send(HttpMethod.Get, "/api/referee/queue", everywhere.Token).DataAsync<RefereeQueueDto>()).Items.Single(d => d.MatchId == m.Id);
        await Status(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/referee/disputes/{row.Id}", scoped.Token);
        await Status(HttpStatusCode.NotFound, HttpMethod.Post, $"/api/referee/disputes/{row.Id}/claim", scoped.Token);
        // Evidence before claiming: hidden. After claiming: visible to the assigned referee only.
        Assert.Empty((await _f.Send(HttpMethod.Get, $"/api/referee/disputes/{row.Id}", everywhere.Token).DataAsync<DisputeDetailDto>()).Evidence);
        Assert.Equal(2, (await _f.Send(HttpMethod.Post, $"/api/referee/disputes/{row.Id}/claim", everywhere.Token).DataAsync<DisputeDetailDto>()).Evidence.Length);
        await Status(HttpStatusCode.Conflict, HttpMethod.Post, $"/api/referee/disputes/{row.Id}/claim", (await _f.RefereeAsync(admin)).Token);
        // Revoking the role returns the case to the queue.
        await Status(HttpStatusCode.OK, HttpMethod.Delete, $"/api/admin/referees/{everywhere.Id}", admin.Token);
        var after = await _f.Send(HttpMethod.Get, "/api/admin/disputes?status=unclaimed", admin.Token).DataAsync<KultVibe.Shared.Wrappers.PagedResult<DisputeRowDto>>();
        Assert.Contains(after.Items, d => d.Id == row.Id);
    }
}
