using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Profiles;
using KultVibe.Infrastructure.Compete;
using KultVibe.Infrastructure.ExternalServices.Sms;
using KultVibe.Infrastructure.Profiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KultVibe.Api.Tests.Unit;

public class EloTests
{
    [Fact]
    public void Equal_ratings_move_by_half_of_k()
    {
        Assert.Equal((16, -16), Elo.Apply(1000, 1000));
        Assert.Equal(0.5, Elo.Expected(1500, 1500), 6);
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(2099, 32)]
    [InlineData(2100, 16)]
    [InlineData(2600, 16)]
    public void K_is_32_below_2100_and_16_from_2100(int rating, int k) => Assert.Equal(k, Elo.KFactor(rating));

    [Fact]
    public void Each_player_uses_their_own_k()
    {
        // 2100 beats 2000: expected 0.64 -> winner (K16) +6, loser (K32) -12.
        var (w, l) = Elo.Apply(2100, 2000);
        Assert.Equal(6, w);
        Assert.Equal(-12, l);
    }

    [Fact]
    public void Upsets_pay_more_than_expected_wins()
    {
        var (upset, _) = Elo.Apply(1000, 1400);
        var (expected, _) = Elo.Apply(1400, 1000);
        Assert.Equal(29, upset);
        Assert.Equal(3, expected);
        Assert.Equal(1.0, Elo.Expected(1200, 1000) + Elo.Expected(1000, 1200), 9);
    }

    [Fact]
    public void Everyone_starts_at_1000() => Assert.Equal(1000, Elo.StartingRating);
}

public class RankTierTests
{
    private static readonly RankThreshold[] Ladder = RankThreshold.Defaults;

    [Theory]
    [InlineData(0, "Gravel")]
    [InlineData(1000, "Gravel")]
    [InlineData(1099, "Gravel")]
    [InlineData(1100, "CopperShield")]
    [InlineData(1249, "CopperShield")]
    [InlineData(1250, "IronFang")]
    [InlineData(1400, "Savanna")]
    [InlineData(1550, "Lion")]
    [InlineData(1750, "Obsidian")]
    [InlineData(1950, "DiamondFang")]
    [InlineData(2099, "DiamondFang")]
    [InlineData(2100, "ArenaKing")]
    [InlineData(3000, "ArenaKing")]
    public void Tier_matches_the_D2_floors(int elo, string tier) => Assert.Equal(tier, RankTiers.For(elo, Ladder).Tier);

    [Fact]
    public void Next_tier_and_overall_rank()
    {
        Assert.Equal("CopperShield", RankTiers.Next(1000, Ladder)!.Tier);
        Assert.Null(RankTiers.Next(2100, Ladder));
        Assert.Equal("Lion", RankTiers.Overall(new[] { 1020, 1600, 1300 }, Ladder).Tier);
        Assert.Equal("Gravel", RankTiers.Overall(Array.Empty<int>(), Ladder).Tier);
        var summary = RankService.Overall(new[] { 1260 }, Ladder);
        Assert.Equal(("IronFang", "Savanna", 1400), (summary.Tier, summary.NextTier, summary.NextTierMinElo!.Value));
    }
}

public class StreakTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static DateOnly D(int daysAgo) => Today.AddDays(-daysAgo);

    [Fact]
    public void No_matches_no_streak() => Assert.Equal((0, 0), Streaks.Compute(Array.Empty<DateOnly>(), Today));

    [Fact]
    public void Today_and_yesterday_both_keep_the_streak_alive()
    {
        Assert.Equal((1, 1), Streaks.Compute(new[] { D(0) }, Today));
        Assert.Equal((1, 1), Streaks.Compute(new[] { D(1) }, Today));
        Assert.Equal((3, 3), Streaks.Compute(new[] { D(0), D(1), D(2), D(2) }, Today));
        Assert.Equal((2, 2), Streaks.Compute(new[] { D(1), D(2) }, Today));
    }

    [Fact]
    public void A_missed_day_breaks_the_current_streak_but_longest_is_kept()
    {
        Assert.Equal((0, 4), Streaks.Compute(new[] { D(2), D(3), D(4), D(5) }, Today));
        Assert.Equal((1, 4), Streaks.Compute(new[] { D(0), D(2), D(3), D(4), D(5) }, Today));
    }

    [Fact]
    public void Days_are_Lagos_days()
    {
        Assert.Equal(new DateOnly(2026, 12, 4), Streaks.LagosDay(new DateTime(2026, 12, 3, 23, 30, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateOnly(2026, 12, 3), Streaks.LagosDay(new DateTime(2026, 12, 3, 22, 59, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Weeks_start_monday_midnight_in_Lagos()
    {
        // Thursday 3 Dec 2026, 10:00 UTC -> Monday 30 Nov 00:00 WAT = Sunday 29 Nov 23:00 UTC.
        Assert.Equal(new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc), LeaderboardService.WeekStartUtc(new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)));
        // Sunday 6 Dec 23:30 UTC is already Monday 7 Dec in Lagos.
        Assert.Equal(new DateTime(2026, 12, 6, 23, 0, 0, DateTimeKind.Utc), LeaderboardService.WeekStartUtc(new DateTime(2026, 12, 6, 23, 30, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc), LeaderboardService.MonthStartUtc(new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)));
    }
}

public class PhoneAndReferralTests
{
    [Theory]
    [InlineData("08031234567", "2348031234567")]
    [InlineData("+234 803 123 4567", "2348031234567")]
    [InlineData("2347031234567", "2347031234567")]
    [InlineData("9031234567", "2349031234567")]
    [InlineData("0803-123-4567", "2348031234567")]
    public void Nigerian_numbers_normalise_to_234(string input, string expected) => Assert.Equal(expected, PhoneNumbers.Normalise(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("06031234567")]
    [InlineData("+447911123456")]
    [InlineData("080312345678")]
    public void Invalid_numbers_are_rejected(string? input) => Assert.Null(PhoneNumbers.Normalise(input));

    [Fact]
    public void Masking_hides_the_last_three_digits() => Assert.Equal("2348031234***", PhoneNumbers.Mask("2348031234567"));

    [Fact]
    public void Referral_codes_are_readable_and_random()
    {
        var codes = Enumerable.Range(0, 200).Select(_ => ReferralCodes.Generate()).ToArray();
        Assert.All(codes, c => Assert.Matches("^[A-HJ-NP-Z2-9]{8}$", c));
        Assert.True(codes.Distinct().Count() > 195);
    }

    [Theory]
    [InlineData(null, null, false, "direct")]
    [InlineData(null, "ABCD2345", true, "referral")]
    [InlineData(null, "Instagram", false, "instagram")]
    [InlineData("TikTok", "whatever", false, "tiktok")]
    [InlineData(null, "<script>x</script>", false, "scriptxscript")]
    [InlineData(null, "!!!", false, "direct")]
    public void Sources_are_derived_and_cleaned(string? explicitSource, string? referral, bool member, string expected)
        => Assert.Equal(expected, ReferralCodes.DeriveSource(explicitSource, referral, member));
}

public class TermiiAdapterTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses;
        public List<string> Bodies { get; } = new();
        public List<Uri> Urls { get; } = new();
        public StubHandler(params Func<HttpResponseMessage>[] responses) => _responses = new Queue<Func<HttpResponseMessage>>(responses);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!);
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return _responses.Count > 0 ? _responses.Dequeue()() : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private static readonly TermiiOptions Options = new() { ApiKey = "key-123", BaseUrl = "https://termii.test/", SenderId = "KultVibe" };

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static TermiiSmsSender Sender(StubHandler handler, ILogger<TermiiSmsSender>? logger = null)
        => new(new HttpClient(handler), Microsoft.Extensions.Options.Options.Create(Options), logger ?? NullLogger<TermiiSmsSender>.Instance, _ => TimeSpan.Zero);

    [Fact]
    public async Task Sends_on_the_dnd_channel_with_a_normalised_number_and_reads_the_message_id()
    {
        var handler = new StubHandler(() => Ok("""{"code":"ok","balance":100,"message_id":9122821270554876574,"message":"Successfully Sent","message_id_str":"9122821270554876574"}"""));
        var logger = new CapturingLogger<TermiiSmsSender>();
        var result = await Sender(handler, logger).SendAsync("08031234567", "Your KultVibe code is 482913.");

        Assert.True(result.Accepted);
        Assert.Equal("9122821270554876574", result.MessageId);
        Assert.Equal("https://termii.test/api/sms/send", handler.Urls.Single().ToString());
        using var body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal("2348031234567", body.RootElement.GetProperty("to").GetString());
        Assert.Equal("dnd", body.RootElement.GetProperty("channel").GetString());
        Assert.Equal("KultVibe", body.RootElement.GetProperty("from").GetString());
        Assert.Equal("plain", body.RootElement.GetProperty("type").GetString());
        // Logs never carry the code, the full number or the key.
        Assert.All(logger.Lines, l => Assert.DoesNotContain("482913", l));
        Assert.All(logger.Lines, l => Assert.DoesNotContain("2348031234567", l));
        Assert.All(logger.Lines, l => Assert.DoesNotContain("key-123", l));
        Assert.Contains(logger.Lines, l => l.Contains("2348031234***"));
    }

    [Fact]
    public async Task Retries_server_errors_only()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.BadGateway), () => Ok("""{"message_id_str":"abc"}"""));
        var result = await Sender(handler).SendAsync("2348031234567", "x");
        Assert.True(result.Accepted);
        Assert.Equal(2, handler.Bodies.Count);

        var rejected = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
        Assert.False((await Sender(rejected).SendAsync("2348031234567", "x")).Accepted);
        Assert.Single(rejected.Bodies);

        var down = new StubHandler();
        Assert.False((await Sender(down).SendAsync("2348031234567", "x")).Accepted);
        Assert.Equal(3, down.Bodies.Count);
    }

    [Fact]
    public async Task Refuses_numbers_that_are_not_nigerian_mobiles()
        => await Assert.ThrowsAsync<ArgumentException>(() => Sender(new StubHandler()).SendAsync("+447911123456", "x"));

    [Fact]
    public void Webhook_signature_is_hmac_sha512_of_the_raw_body()
    {
        var body = Encoding.UTF8.GetBytes("""{"message_id":"1","status":"DELIVERED"}""");
        var mac = HMACSHA512.HashData(Encoding.UTF8.GetBytes("s3cret"), body);
        Assert.True(TermiiWebhookHandler.SignatureValid(body, Convert.ToHexString(mac), "s3cret"));
        Assert.True(TermiiWebhookHandler.SignatureValid(body, Convert.ToHexString(mac).ToLowerInvariant(), "s3cret"));
        Assert.True(TermiiWebhookHandler.SignatureValid(body, Convert.ToBase64String(mac), "s3cret"));
        Assert.False(TermiiWebhookHandler.SignatureValid(body, Convert.ToHexString(mac), "other"));
        Assert.False(TermiiWebhookHandler.SignatureValid(body, null, "s3cret"));
        Assert.False(TermiiWebhookHandler.SignatureValid(body, "", "s3cret"));
        Assert.False(TermiiWebhookHandler.SignatureValid(body, Convert.ToHexString(mac), ""));
        Assert.False(TermiiWebhookHandler.SignatureValid(body.Append((byte)' ').ToArray(), Convert.ToHexString(mac), "s3cret"));
    }
}

public class CloudinaryAvatarTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        private readonly HttpResponseMessage _resource;
        public Stub(HttpResponseMessage resource) => _resource = resource;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(request.Method == HttpMethod.Get ? _resource : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private static CloudinaryAvatarService Service(Stub stub)
        => new(new HttpClient(stub), Options.Create(new CloudinaryOptions { CloudName = "kv", ApiKey = "k", ApiSecret = "secret", MaxAvatarBytes = 1000 }), null!, TimeProvider.System);

    [Fact]
    public async Task Signature_pins_folder_public_id_and_formats()
    {
        var user = Guid.NewGuid();
        var sig = await Service(new Stub(new HttpResponseMessage(HttpStatusCode.NotFound))).CreateSignatureAsync(user);
        Assert.Equal($"kultvibe/avatars/{user:N}", sig.Folder);
        Assert.Equal("jpg,jpeg,png,webp", sig.AllowedFormats);
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"allowed_formats={sig.AllowedFormats}&folder={sig.Folder}&public_id={sig.PublicId}&timestamp={sig.Timestamp}&transformation={sig.Transformation}secret"))).ToLowerInvariant();
        Assert.Equal("c_limit,w_1024,h_1024", sig.Transformation);
        Assert.Equal(expected, sig.Signature);
        Assert.Equal(1000, sig.MaxBytes);
    }

    [Fact]
    public async Task Confirm_rejects_other_users_uploads_and_oversized_or_wrong_files()
    {
        var user = Guid.NewGuid();
        var stub = new Stub(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"bytes":5000,"format":"png","version":1}""") });
        await Assert.ThrowsAsync<ValidationException>(() => Service(stub).ConfirmAsync(user, new ConfirmAvatarRequest { PublicId = $"kultvibe/avatars/{Guid.NewGuid():N}/x" }));
        Assert.Empty(stub.Requests);

        await Assert.ThrowsAsync<ValidationException>(() => Service(stub).ConfirmAsync(user, new ConfirmAvatarRequest { PublicId = $"kultvibe/avatars/{user:N}/abc" }));
        Assert.Contains(stub.Requests, r => r.Method == HttpMethod.Post && r.RequestUri!.ToString().EndsWith("image/destroy"));

        var gif = new Stub(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"bytes":500,"format":"gif","version":1}""") });
        await Assert.ThrowsAsync<ValidationException>(() => Service(gif).ConfirmAsync(user, new ConfirmAvatarRequest { PublicId = $"kultvibe/avatars/{user:N}/abc" }));
    }
}
