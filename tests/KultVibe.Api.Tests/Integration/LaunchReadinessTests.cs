using System.Net;
using System.Net.Http.Json;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Api.Tests.Integration;

/// <summary>Prompt 4, part A: owner preview mode. Only allow-listed emails (and admins) get in; everyone else sees "Closed".</summary>
public class PreviewModeTests : IClassFixture<PreviewModeTests.PreviewFactory>
{
    public const string OwnerEmail = "owner-preview@example.com";
    public const string TesterEmail = "Tester-Preview@Example.com";
    public const string ThirdEmail = "third-preview@example.com";

    public sealed class PreviewFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:AccountsOpen"] = "false",
            ["Features:AccountsMode"] = "Preview",
            ["Accounts:PreviewAllowList"] = $"{OwnerEmail}, {TesterEmail};{ThirdEmail}",
        };
    }

    private readonly PreviewFactory _factory;
    public PreviewModeTests(PreviewFactory factory) => _factory = factory;

    private Task<TestPlayer> AdminAsync() => _admin ??= _factory.CreateAdminWithEmailAsync(OwnerEmail);
    private static Task<TestPlayer>? _admin;

    [Fact]
    public async Task Public_config_reports_preview()
    {
        var config = await _factory.Send(HttpMethod.Get, "/api/public/config").DataAsync<PublicConfigDto>();
        Assert.Equal("Preview", config.AccountsMode);
        Assert.False(config.OAuthGoogle);
    }

    [Fact]
    public async Task Allow_listed_email_registers_verifies_and_signs_in_case_insensitively()
    {
        var player = await _factory.CreatePlayerAsync(email: TesterEmail.ToUpperInvariant());
        var login = await _factory.CreateHttpsClient().PostAsJsonAsync("/api/auth/login", new { email = TesterEmail, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.NotEqual(Guid.Empty, player.Id);
    }

    [Fact]
    public async Task Email_not_on_the_list_gets_the_same_reply_as_closed_and_nothing_is_sent()
    {
        var email = AuthHelpers.NewEmail();
        var client = _factory.CreateHttpsClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = AuthHelpers.Password, acceptTerms = true });
        Assert.Equal(HttpStatusCode.NotFound, register.StatusCode);
        var body = await register.BodyAsync<object>();
        Assert.Equal(IAccountsAccess.NotOpenMessage, body.Message);
        Assert.Null(_factory.AuthEmail.LatestCode(email));

        foreach (var (url, payload) in new (string, object)[]
        {
            ("/api/auth/login", new { email, password = AuthHelpers.Password }),
            ("/api/auth/resend-otp", new { email }),
            ("/api/auth/forgot-password", new { email }),
        })
        {
            var response = await client.PostAsJsonAsync(url, payload);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(IAccountsAccess.NotOpenMessage, (await response.BodyAsync<object>()).Message);
        }
        // OAuth has no allow-list check, so it stays closed until Open.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/auth/oauth/providers")).StatusCode);
    }

    [Fact]
    public async Task Admin_edits_the_list_and_the_change_applies_at_once()
    {
        var admin = await AdminAsync();
        var newcomer = AuthHelpers.NewEmail();
        var client = _factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/auth/register", new { email = newcomer, password = AuthHelpers.Password, acceptTerms = true })).StatusCode);

        var current = await _factory.Send(HttpMethod.Get, "/api/admin/settings/accounts", admin.Token).DataAsync<AccountsSettingsDto>();
        Assert.Equal("Preview", current.Mode);
        Assert.Contains(TesterEmail.ToLowerInvariant(), current.PreviewAllowList);

        var saved = await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token,
            new { previewAllowList = current.PreviewAllowList.Append(newcomer.ToUpperInvariant()).ToArray() }).DataAsync<AccountsSettingsDto>();
        Assert.Contains(newcomer, saved.PreviewAllowList);
        var player = await _factory.CreatePlayerAsync(email: newcomer);

        // Removing them ends their access: sign-in answers like Closed again.
        await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token,
            new { previewAllowList = current.PreviewAllowList }).DataAsync<AccountsSettingsDto>();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = player.Email, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.NotFound, login.StatusCode);

        var bad = await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token, new { previewAllowList = new[] { "not-an-email" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Only_admins_can_read_or_change_accounts_settings()
    {
        var tester = await _factory.CreatePlayerAsync(email: ThirdEmail);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.Send(HttpMethod.Get, "/api/admin/settings/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", tester.Token, new { mode = "Open" })).StatusCode);
    }
}

/// <summary>Prompt 4: switching modes is an admin setting (no redeploy), including Preview to Open and back.</summary>
public class AccountsModeSwitchTests : IClassFixture<AccountsModeSwitchTests.SwitchFactory>
{
    public sealed class SwitchFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:AccountsOpen"] = "false",
            ["Features:AccountsMode"] = "Preview",
            ["Accounts:PreviewAllowList"] = PreviewModeTests.OwnerEmail,
        };
    }

    private readonly SwitchFactory _factory;
    public AccountsModeSwitchTests(SwitchFactory factory) => _factory = factory;

    [Fact]
    public async Task Preview_to_open_to_closed()
    {
        var admin = await _factory.CreateAdminWithEmailAsync(PreviewModeTests.OwnerEmail);
        var stranger = AuthHelpers.NewEmail();
        var client = _factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.RegisterAsync(stranger)).StatusCode);

        var open = await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token, new { mode = "Open" }).DataAsync<AccountsSettingsDto>();
        Assert.Equal("Open", open.Mode);
        Assert.Equal("admin", open.ModeSource);
        Assert.Equal("Open", (await _factory.Send(HttpMethod.Get, "/api/public/config").DataAsync<PublicConfigDto>()).AccountsMode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.RegisterAsync(stranger)).StatusCode);

        await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token, new { mode = "Closed" }).DataAsync<AccountsSettingsDto>();
        Assert.Equal(HttpStatusCode.NotFound, (await client.RegisterAsync(AuthHelpers.NewEmail())).StatusCode);

        var invalid = await _factory.Send(HttpMethod.Put, "/api/admin/settings/accounts", admin.Token, new { mode = "Sometimes" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}

/// <summary>Prompt 4, parts B, D and E (accounts Open, as in the base factory).</summary>
public class LaunchReadinessTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public LaunchReadinessTests(KultVibeApiFactory factory) => _factory = factory;

    private Task<TestPlayer> AdminAsync() => _admin ??= _factory.CreateAdminAsync();
    private static Task<TestPlayer>? _admin;

    [Fact]
    public async Task Registration_requires_terms_acceptance_and_records_consent()
    {
        var client = _factory.CreateHttpsClient();
        var email = AuthHelpers.NewEmail();
        var refused = await client.PostAsJsonAsync("/api/auth/register", new { email, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = await refused.BodyAsync<object>();
        Assert.Contains(LegalTerms.MustAcceptMessage, body.Errors ?? new List<string>());
        Assert.Null(_factory.AuthEmail.LatestCode(email));

        var accepted = await client.PostAsJsonAsync("/api/auth/register", new { email, password = AuthHelpers.Password, acceptTerms = true, marketingConsent = true });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var verify = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code = _factory.AuthEmail.LatestCode(email) });
        var session = (await verify.BodyAsync<AuthResponse>()).Data!;
        var me = session.User;
        Assert.Equal(LegalTerms.Version, me.TermsVersion);
        Assert.True(me.MarketingConsent);

        var off = await client.SendWithTokenAsync(HttpMethod.Patch, "/api/users/me", session.AccessToken, new { marketingConsent = false });
        Assert.False((await off.BodyAsync<UserDto>()).Data!.MarketingConsent);
    }

    [Fact]
    public async Task Only_one_tournament_is_featured_at_a_time()
    {
        var admin = await AdminAsync();
        var first = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("Founders Cup Qualifier", featured: true)).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        Assert.True(first.IsFeatured);
        var second = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("KultVibe Founders Cup", featured: true)).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        Assert.True(second.IsFeatured);

        var featured = await _factory.Send(HttpMethod.Get, "/api/tournaments/featured").DataAsync<TournamentListItemDto>();
        Assert.Equal(second.Id, featured.Id);
        Assert.Equal(new[] { "1st: ₦50,000", "2nd: ₦20,000" }, featured.PrizeBreakdown);
        Assert.Equal("Mobile", featured.Platform);
        Assert.Equal(8, featured.SpotsLeft);
        Assert.False((await _factory.Send(HttpMethod.Get, $"/api/admin/tournaments/{first.Id}", admin.Token).DataAsync<TournamentDetailDto>()).IsFeatured);
    }

    [Fact]
    public async Task Group_link_is_only_for_registered_players_and_admins()
    {
        var admin = await AdminAsync();
        var t = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("Link Check Cup")).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        Assert.Equal("https://chat.whatsapp.com/AbCdEf123", t.CommunityLink);

        var anonymous = await _factory.Send(HttpMethod.Get, $"/api/tournaments/{t.Id}").DataAsync<TournamentDetailDto>();
        Assert.Null(anonymous.CommunityLink);
        Assert.True(anonymous.HasCommunityLink);

        var player = await _factory.CreatePlayerAsync();
        var registered = await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", player.Token).DataAsync<TournamentDetailDto>();
        Assert.Equal("https://chat.whatsapp.com/AbCdEf123", registered.CommunityLink);
        Assert.Equal(7, registered.SpotsLeft);

        var bad = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("Bad Link Cup", link: "http://evil.example/whatsapp"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Registration_csv_is_admin_only_and_lists_players()
    {
        var admin = await AdminAsync();
        var t = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("Export Cup")).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        var player = await _factory.CreatePlayerAsync();
        await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", player.Token).DataAsync<TournamentDetailDto>();
        var url = $"/api/admin/tournaments/{t.Id}/registrations.csv";

        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.Send(HttpMethod.Get, url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.Send(HttpMethod.Get, url, player.Token)).StatusCode);

        var csv = await _factory.Send(HttpMethod.Get, url, admin.Token);
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        var text = await csv.Content.ReadAsStringAsync();
        var lines = text.TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("handle,email,phone,city,registered_at_utc", lines[0]);
        Assert.Contains(lines, l => l.StartsWith($"{player.Handle},{player.Email},,Lagos,"));
    }

    [Fact]
    public void Csv_values_cannot_become_spreadsheet_formulas()
    {
        Assert.Equal("'=HYPERLINK(1)", KultVibe.Infrastructure.Compete.TournamentService.Csv("=HYPERLINK(1)"));
        Assert.Equal("\"a,b\"", KultVibe.Infrastructure.Compete.TournamentService.Csv("a,b"));
        Assert.Equal(string.Empty, KultVibe.Infrastructure.Compete.TournamentService.Csv(null));
    }

    [Fact]
    public async Task Mark_winner_sets_places_and_awards_the_founders_cup_champion()
    {
        var admin = await AdminAsync();
        var t = await _factory.Send(HttpMethod.Post, "/api/admin/tournaments", admin.Token, Body("KultVibe Founders Cup Final")).DataAsync<TournamentDetailDto>(HttpStatusCode.Created);
        var players = new List<TestPlayer>();
        for (var i = 0; i < 4; i++)
        {
            var p = await _factory.CreatePlayerAsync();
            await _factory.Send(HttpMethod.Post, $"/api/tournaments/{t.Id}/registration", p.Token).DataAsync<TournamentDetailDto>();
            players.Add(p);
        }
        var outsider = await _factory.CreatePlayerAsync();
        var refused = await _factory.Send(HttpMethod.Post, $"/api/admin/tournaments/{t.Id}/places", admin.Token, new { firstHandle = outsider.Handle });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.Send(HttpMethod.Post, $"/api/admin/tournaments/{t.Id}/places", players[0].Token, new { firstHandle = players[0].Handle })).StatusCode);

        var marked = await _factory.Send(HttpMethod.Post, $"/api/admin/tournaments/{t.Id}/places", admin.Token,
            new { firstHandle = players[0].Handle, secondHandle = players[1].Handle, thirdHandle = "@" + players[2].Handle }).DataAsync<TournamentDetailDto>();
        Assert.Equal("Completed", marked.Status);
        Assert.Equal(new[] { players[0].Handle, players[1].Handle, players[2].Handle }, marked.Placements.Select(p => p.Player.Handle));

        var champion = await _factory.Send(HttpMethod.Get, $"/api/players/{players[0].Handle}").DataAsync<PublicProfileDto>();
        Assert.Contains(champion.Achievements, a => a.Key == "founders-cup-champion" && a.Completed);
        Assert.Contains(champion.Achievements, a => a.Key == "tournament-champion" && a.Completed);
        Assert.Contains(champion.Placements, p => p.TournamentId == t.Id && p.Place == 1);
        var third = await _factory.Send(HttpMethod.Get, $"/api/players/{players[2].Handle}").DataAsync<PublicProfileDto>();
        Assert.Contains(third.Achievements, a => a.Key == "tournament-podium" && a.Completed);
        Assert.DoesNotContain(third.Achievements, a => a.Key == "founders-cup-champion" && a.Completed);

        // A correction moves the title: the old champion loses it, the new one gains it.
        await _factory.Send(HttpMethod.Post, $"/api/admin/tournaments/{t.Id}/places", admin.Token,
            new { firstHandle = players[3].Handle, secondHandle = players[1].Handle }).DataAsync<TournamentDetailDto>();
        var former = await _factory.Send(HttpMethod.Get, $"/api/players/{players[0].Handle}").DataAsync<PublicProfileDto>();
        Assert.DoesNotContain(former.Achievements, a => a.Key == "founders-cup-champion" && a.Completed);
        Assert.Empty(former.Placements);
        var newChampion = await _factory.Send(HttpMethod.Get, $"/api/players/{players[3].Handle}").DataAsync<PublicProfileDto>();
        Assert.Contains(newChampion.Achievements, a => a.Key == "founders-cup-champion" && a.Completed);
    }

    [Fact]
    public async Task Public_config_is_cacheable_and_reports_open()
    {
        var response = await _factory.Send(HttpMethod.Get, "/api/public/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("public", response.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.Equal("Open", (await response.BodyAsync<PublicConfigDto>()).Data!.AccountsMode);
    }

    private static object Body(string title, bool featured = false, string link = "https://chat.whatsapp.com/AbCdEf123") => new
    {
        title, game = "EA FC", format = "SingleElimination", capacity = 8,
        registrationDeadline = DateTime.UtcNow.AddDays(2), startsAt = DateTime.UtcNow.AddDays(3), checkInAt = DateTime.UtcNow.AddDays(3).AddMinutes(-30),
        prizeDescription = "₦70,000 in prizes", prizeBreakdown = new[] { "1st: ₦50,000", "2nd: ₦20,000", " " },
        platform = "mobile", communityLink = link, isFeatured = featured, rules = "## Rules\n- Best of three", city = "Lagos",
    };
}
