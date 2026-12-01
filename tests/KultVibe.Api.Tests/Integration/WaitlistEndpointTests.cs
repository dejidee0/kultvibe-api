using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Application.Interfaces;
using KultVibe.Domain.Entities;
using KultVibe.Domain.Exceptions;
using KultVibe.Shared.Wrappers;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Waitlist endpoints through the real pipeline against a local database.</summary>
public class WaitlistEndpointTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    private readonly HttpClient _client;

    public WaitlistEndpointTests(KultVibeApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string UniqueEmail() => $"user-{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task Post_signup_returns_201_with_envelope_and_sends_email()
    {
        var email = UniqueEmail();
        var response = await _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada Obi", email, userType = "Creator", interests = new[] { "Music" } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<WaitlistSignupResponse>>();
        Assert.NotNull(body);
        Assert.True(body!.Success);
        Assert.Equal(email, body.Data!.Email);
        Assert.Null(body.Errors);
        Assert.Contains(email, _factory.Email.Sent);
    }

    [Fact]
    public async Task Post_invalid_signup_returns_400_with_errors()
    {
        var response = await _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada", email = "nope" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<object>>();
        Assert.False(body!.Success);
        Assert.Contains("Please enter a valid email address", body.Errors!);
    }

    [Fact]
    public async Task Post_duplicate_returns_409_with_envelope()
    {
        var email = UniqueEmail();
        var first = await _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada", email });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada", email = email.ToUpperInvariant() });

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var body = await second.Content.ReadFromJsonAsync<ApiResponse<object>>();
        Assert.False(body!.Success);
        Assert.Equal("This email is already on the waitlist", body.Message);
    }

    [Fact]
    public async Task Racing_duplicate_insert_is_reported_as_conflict_not_500()
    {
        // Simulates the race: the pre-check passed for both requests, so the second insert
        // reaches the database and hits the unique index on Email.
        var email = UniqueEmail();
        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IWaitlistRepository>();
            await repo.AddAsync(new WaitlistEntry { FullName = "First", Email = email });
        }

        using var raceScope = _factory.Services.CreateScope();
        var raceRepo = raceScope.ServiceProvider.GetRequiredService<IWaitlistRepository>();
        var ex = await Assert.ThrowsAsync<ConflictException>(() =>
            raceRepo.AddAsync(new WaitlistEntry { FullName = "Second", Email = email }));
        Assert.Equal("This email is already on the waitlist", ex.Message);
    }

    [Fact]
    public async Task Concurrent_identical_signups_never_return_500()
    {
        var email = UniqueEmail();
        var requests = Enumerable.Range(0, 4)
            .Select(_ => _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada", email }));
        var responses = await Task.WhenAll(requests);

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created),
            r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
    }

    [Fact]
    public async Task Count_returns_envelope_with_current_total()
    {
        var before = await _client.GetFromJsonAsync<ApiResponse<WaitlistCountResponse>>("/api/waitlist/count");
        await _client.PostAsJsonAsync("/api/waitlist", new { fullName = "Ada", email = UniqueEmail() });
        var after = await _client.GetFromJsonAsync<ApiResponse<WaitlistCountResponse>>("/api/waitlist/count");

        Assert.True(before!.Success);
        Assert.True(after!.Data!.Count >= before.Data!.Count + 1);
    }
}
