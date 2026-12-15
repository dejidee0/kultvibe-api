using System.Net;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;

namespace KultVibe.Api.Tests.Security;

/// <summary>G3: RFC 9116 security.txt with hello@kultvibe.com and a future Expires.</summary>
public class SecurityTxtTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public SecurityTxtTests(KultVibeApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Served_as_plain_text_with_contact_and_expiry()
    {
        var response = await _factory.CreateHttpsClient().GetAsync("/.well-known/security.txt");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Contact: mailto:hello@kultvibe.com", body);
        var expires = DateTimeOffset.Parse(body.Split('\n').Single(l => l.StartsWith("Expires: ")).Substring(9));
        var now = _factory.Clock.GetUtcNow();
        Assert.InRange(expires, now.AddMonths(4), now.AddYears(1));
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateHttpsClient().GetAsync("/.well-known/other.txt")).StatusCode);
    }

    [Fact]
    public void Expiry_is_always_less_than_a_year_ahead()
    {
        foreach (var day in new[] { new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero) })
        {
            var expires = DateTimeOffset.Parse(SecurityTxt.Body(day, "x").Split('\n')[1].Substring(9));
            Assert.InRange(expires, day.AddMonths(5), day.AddYears(1));
        }
    }
}
