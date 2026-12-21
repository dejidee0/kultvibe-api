using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Application.Admin;
using KultVibe.Application.Identity;

namespace KultVibe.Api.Tests.Integration;

/// <summary>
/// Prompt 6, G: each public stat block has an admin-set display threshold, served in the public config,
/// and the public config lists only the tournament formats that are switched on.
/// </summary>
public class DisplayThresholdTests : IClassFixture<DisplayThresholdTests.FormatsFactory>
{
    public sealed class FormatsFactory : KultVibeApiFactory
    {
        protected override IDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Features:Formats:RoundRobin"] = "false",
            ["Features:Formats:GroupStage"] = "false",
        };

        private Task<TestPlayer>? _admin;
        /// <summary>Bootstrap makes only the first admin per host, so the class shares one.</summary>
        public Task<TestPlayer> AdminAsync() => _admin ??= this.CreateAdminAsync();
    }

    private readonly FormatsFactory _factory;
    public DisplayThresholdTests(FormatsFactory factory) => _factory = factory;

    [Fact]
    public async Task Public_config_lists_enabled_formats_only()
    {
        var config = await _factory.Send(HttpMethod.Get, "/api/public/config").DataAsync<PublicConfigDto>();
        Assert.Equal(new[] { "SingleElimination", "DoubleElimination" }, config.EnabledFormats);
    }

    [Fact]
    public async Task Admin_sets_a_threshold_and_the_public_config_serves_it()
    {
        var admin = await _factory.AdminAsync();
        var defaults = await _factory.Send(HttpMethod.Get, "/api/admin/settings/display", admin.Token).DataAsync<List<DisplayThresholdDto>>();
        Assert.Contains(defaults, d => d.Block == StatBlocks.WaitlistCount && d.Default == 25);
        Assert.Contains(defaults, d => d.Block == StatBlocks.TournamentEntries && d.Default == 4);

        var saved = await _factory.Send(HttpMethod.Put, "/api/admin/settings/display", admin.Token,
            new { values = new Dictionary<string, int> { [StatBlocks.WaitlistCount] = 500 } }).DataAsync<List<DisplayThresholdDto>>();
        Assert.Equal(500, saved.Single(d => d.Block == StatBlocks.WaitlistCount).Value);
        Assert.Equal(4, saved.Single(d => d.Block == StatBlocks.TournamentEntries).Value);

        var config = await _factory.Send(HttpMethod.Get, "/api/public/config").DataAsync<PublicConfigDto>();
        Assert.Equal(500, config.StatThresholds[StatBlocks.WaitlistCount]);
        Assert.Equal(4, config.StatThresholds[StatBlocks.TournamentEntries]);
    }

    [Fact]
    public async Task Out_of_range_or_unknown_blocks_are_rejected_and_players_cannot_change_them()
    {
        var admin = await _factory.AdminAsync();
        var tooHigh = await _factory.Send(HttpMethod.Put, "/api/admin/settings/display", admin.Token,
            new { values = new Dictionary<string, int> { [StatBlocks.TournamentEntries] = 129 } });
        Assert.Equal(HttpStatusCode.BadRequest, tooHigh.StatusCode);
        var unknown = await _factory.Send(HttpMethod.Put, "/api/admin/settings/display", admin.Token,
            new { values = new Dictionary<string, int> { ["PrizeMoneyPaid"] = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var player = await _factory.CreatePlayerAsync();
        var forbidden = await _factory.Send(HttpMethod.Put, "/api/admin/settings/display", player.Token,
            new { values = new Dictionary<string, int> { [StatBlocks.WaitlistCount] = 0 } });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
