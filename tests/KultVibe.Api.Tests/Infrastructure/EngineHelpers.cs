using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Domain.Exceptions;
using KultVibe.Infrastructure.Compete.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Infrastructure;

/// <summary>Simulated Cloudinary evidence store: uploads "exist" once signed; phash can be set per file.</summary>
public sealed class FakeEvidenceStore : IEvidenceStore
{
    private readonly ConcurrentDictionary<string, string> _hashes = new();
    private readonly ConcurrentDictionary<string, bool> _rejected = new();

    public bool IsConfigured => true;
    public string FolderFor(Guid matchId, Guid userId) => $"kultvibe/evidence/{matchId:N}/{userId:N}";

    public EvidenceUploadSignatureDto CreateSignature(Guid matchId, Guid userId) => new()
    {
        UploadUrl = "https://upload.invalid/image/upload", ApiKey = "test", Timestamp = 0, Signature = "test", Folder = FolderFor(matchId, userId),
        PublicId = Guid.NewGuid().ToString("N"), AllowedFormats = "jpg,jpeg,png,webp", MaxBytes = 8 * 1024 * 1024, Transformation = CloudinaryEvidenceStore.UploadTransformation,
    };

    public void SetHash(string publicId, string hash) => _hashes[publicId] = hash;
    /// <summary>Simulates a file whose magic bytes do not match (verification deletes it and fails).</summary>
    public void Reject(string publicId) => _rejected[publicId] = true;

    public Task<StoredEvidence> VerifyAsync(string publicId, CancellationToken ct = default)
    {
        if (_rejected.ContainsKey(publicId)) throw new ValidationException("Screenshots must be JPG, PNG or WebP images up to 8 MB");
        var hash = _hashes.GetOrAdd(publicId, _ => Convert.ToHexString(BitConverter.GetBytes(Random.Shared.NextInt64())).ToLowerInvariant());
        return Task.FromResult(new StoredEvidence(publicId, "png", 120_000, 1, hash));
    }

    public (string Url, DateTime ExpiresAt) SignedUrl(string publicId, string format)
        => ($"https://evidence.invalid/{publicId}.{format}?expires_at=600", DateTime.UtcNow.Add(CloudinaryEvidenceStore.LinkLifetime));
}

public static class EngineHelpers
{
    public static object OrgTournamentBody(KultVibeApiFactory f, string format = "SingleElimination", int capacity = 8, string entryType = "Solo",
        string title = "Engine Cup", bool bracketReset = true, int checkInWindow = 30)
    {
        var now = f.Clock.GetUtcNow().UtcDateTime;
        return new
        {
            title, game = "EA FC", format, entryType, capacity,
            registrationDeadline = now.AddHours(20), startsAt = now.AddDays(1),
            checkInWindowMinutes = checkInWindow, responseWindowMinutes = 30, noShowWindowMinutes = 15, bracketReset, groupSize = 4, groupAdvance = 2,
            city = "Lagos", rules = "Best of one.", prizeDescription = "Trophy", prizeBreakdown = new[] { "1st: Trophy" },
        };
    }

    /// <summary>The owner applies, a platform admin approves. Returns the slug.</summary>
    public static async Task<string> ApprovedOrgAsync(this KultVibeApiFactory f, TestPlayer owner, TestPlayer admin)
    {
        var slug = "o" + Guid.NewGuid().ToString("N")[..10];
        var org = await f.Send(HttpMethod.Post, "/api/orgs", owner.Token, new { name = "Org " + slug, slug, contactEmail = "org@example.com", city = "Lagos" })
            .DataAsync<OrganisationDto>(HttpStatusCode.Created);
        await f.Send(HttpMethod.Post, $"/api/admin/organisations/{org.Id}/approve", admin.Token).DataAsync<OrganisationDto>();
        return slug;
    }

    /// <summary>A player the admin makes a referee, signed in again (the role is in the new token) with MFA confirmed.</summary>
    public static async Task<TestPlayer> RefereeAsync(this KultVibeApiFactory f, TestPlayer admin, bool allOrganisations = true, Guid[]? organisationIds = null)
    {
        var player = await f.CreatePlayerAsync();
        await f.Send(HttpMethod.Put, "/api/admin/referees", admin.Token, new { handle = player.Handle, allOrganisations, organisationIds = organisationIds ?? Array.Empty<Guid>() })
            .DataAsync<RefereeDto>();
        var client = f.CreateHttpsClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = player.Email, password = AuthHelpers.Password });
        var token = (await login.BodyAsync<AuthResponse>()).Data!.AccessToken;
        var (mfaToken, secret) = await client.EnrolMfaAsync(f, token);
        return player with { Token = mfaToken, MfaSecret = secret };
    }

    public static async Task<ManageTournamentDto> RunAsync(this KultVibeApiFactory f, string slug, Guid tournamentId, string action, TestPlayer organiser, object? body = null)
        => await f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments/{tournamentId}/{action}", organiser.Token, body).DataAsync<ManageTournamentDto>();

    /// <summary>Uploads one (simulated) screenshot through the signature endpoint and submits the captain's score.</summary>
    public static async Task<MatchRoomDto> SubmitAsync(this KultVibeApiFactory f, TestPlayer captain, Guid matchId, int scoreFor, int scoreAgainst, string? device = null)
    {
        var sig = await f.Send(HttpMethod.Post, $"/api/matches/{matchId}/evidence/signature", captain.Token).DataAsync<EvidenceUploadSignatureDto>();
        var client = f.CreateHttpsClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/matches/{matchId}/result")
        {
            Content = JsonContent.Create(new { scoreFor, scoreAgainst, evidencePublicIds = new[] { $"{sig.Folder}/{sig.PublicId}" } }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", captain.Token);
        if (device is not null) request.Headers.Add("X-Device-Id", device);
        var response = await client.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK) Assert.Fail($"Submit failed {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.BodyAsync<MatchRoomDto>()).Data!;
    }

    public static Task<BracketDto> BracketAsync(this KultVibeApiFactory f, Guid tournamentId, string? token = null)
        => f.Send(HttpMethod.Get, $"/api/tournaments/{tournamentId}/bracket", token).DataAsync<BracketDto>();

    /// <summary>An organisation's tournament with two players, live, its one match Ready.</summary>
    public static async Task<(Guid TournamentId, string Slug, TestPlayer Organiser, TestPlayer A, TestPlayer B, BracketMatchDto Match)> LiveDuelAsync(this KultVibeApiFactory f, TestPlayer admin)
    {
        var organiser = await f.CreatePlayerAsync();
        var slug = await f.ApprovedOrgAsync(organiser, admin);
        var id = (await f.Send(HttpMethod.Post, $"/api/orgs/{slug}/tournaments", organiser.Token, OrgTournamentBody(f, capacity: 2)).DataAsync<ManageTournamentDto>(HttpStatusCode.Created)).Tournament.Id;
        await f.RunAsync(slug, id, "publish", organiser);
        var one = await f.CreatePlayerAsync();
        var two = await f.CreatePlayerAsync();
        foreach (var p in new[] { one, two }) await f.Send(HttpMethod.Post, $"/api/tournaments/{id}/registration", p.Token).DataAsync<TournamentDetailDto>();
        await f.RunAsync(slug, id, "check-in/open", organiser);
        foreach (var p in new[] { one, two }) await f.Send(HttpMethod.Post, $"/api/tournaments/{id}/check-in", p.Token).DataAsync<TournamentDetailDto>();
        await f.RunAsync(slug, id, "go-live", organiser);
        var match = (await f.BracketAsync(id)).Matches.Single();
        var a = match.A!.Name == one.Handle ? one : two;
        var b = a == one ? two : one;
        return (id, slug, organiser, a, b, match);
    }

    public static async Task<TournamentClock.TickResult> TickAsync(this KultVibeApiFactory f)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TournamentClock>().RunOnceAsync();
    }
}
