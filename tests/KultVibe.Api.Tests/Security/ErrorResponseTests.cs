using System.Net;
using System.Net.Http.Json;
using System.Text;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Middleware;
using KultVibe.Application.Common;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Security;

/// <summary>C5: errors are ProblemDetails plus the envelope, with a correlation id and no internals.</summary>
public class ErrorResponseTests : IClassFixture<ErrorResponseTests.BrokenSearchFactory>
{
    private sealed class ThrowingSearch : ISearchService
    {
        public Task<SearchResultDto> SearchAsync(string query, string? type, PageQuery page, CancellationToken ct = default)
            => throw new InvalidOperationException("Secret internal detail: Server=db;Password=hunter2");
    }

    public sealed class BrokenSearchFactory : KultVibeApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s => { s.RemoveAll<ISearchService>(); s.AddScoped<ISearchService, ThrowingSearch>(); });
        }
    }

    private readonly BrokenSearchFactory _factory;
    public ErrorResponseTests(BrokenSearchFactory factory) => _factory = factory;

    private static async Task<(ApiProblem Body, string Raw)> ProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(Problems.ContentType, response.Content.Headers.ContentType?.MediaType);
        var raw = await response.Content.ReadAsStringAsync();
        var body = System.Text.Json.JsonSerializer.Deserialize<ApiProblem>(raw, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal((int)response.StatusCode, body.Status);
        Assert.False(string.IsNullOrEmpty(body.Title));
        Assert.Equal(Assert.Single(response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)), body.CorrelationId);
        Assert.Contains("\"success\":false", raw);
        return (body, raw);
    }

    [Fact]
    public async Task Unhandled_errors_hide_internals_and_carry_a_correlation_id()
    {
        var response = await _factory.CreateHttpsClient().GetAsync("/api/search?q=abc");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var (body, raw) = await ProblemAsync(response);
        Assert.Equal("An unexpected error occurred", body.Message);
        Assert.Equal("/api/search", body.Instance);
        foreach (var leak in new[] { "hunter2", "Secret internal", "InvalidOperationException", " at KultVibe", "StackTrace", ".cs:line" })
            Assert.DoesNotContain(leak, raw);
    }

    [Fact]
    public async Task Malformed_json_and_wrong_types_give_field_messages_without_parser_details()
    {
        var client = _factory.CreateHttpsClient();
        var malformed = await client.PostAsync("/api/waitlist", new StringContent("{\"email\": ", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var (body, raw) = await ProblemAsync(malformed);
        Assert.Equal("Validation failed", body.Message);
        foreach (var leak in new[] { "LineNumber", "BytePosition", "System.", "Path:" }) Assert.DoesNotContain(leak, raw);

        var wrongType = await client.PostAsync("/api/waitlist", new StringContent("{\"email\": 12, \"name\": {\"a\":1}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
        var (_, raw2) = await ProblemAsync(wrongType);
        foreach (var leak in new[] { "LineNumber", "BytePosition", "System.", "Path:" }) Assert.DoesNotContain(leak, raw2);
    }

    [Fact]
    public async Task Domain_errors_auth_errors_and_unknown_routes_share_the_shape()
    {
        var client = _factory.CreateHttpsClient();
        var invalid = await client.PostAsJsonAsync("/api/waitlist", new { email = "not-an-email" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.NotEmpty((await ProblemAsync(invalid)).Body.Errors!);

        var anonymous = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("Sign in to continue", (await ProblemAsync(anonymous)).Body.Message);

        var missing = await client.GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await ProblemAsync(missing);

        var noHeader = await client.PostAsync("/api/auth/refresh", null);
        Assert.Equal(HttpStatusCode.BadRequest, noHeader.StatusCode);
        Assert.Equal("Missing X-KV-Client header", (await ProblemAsync(noHeader)).Body.Message);
    }

    [Fact]
    public async Task A_plain_caller_correlation_id_is_echoed_and_a_hostile_one_replaced()
    {
        var client = _factory.CreateHttpsClient();
        using var good = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        good.Headers.Add(CorrelationIdMiddleware.HeaderName, "support-ticket-12345");
        Assert.Equal("support-ticket-12345", Assert.Single((await client.SendAsync(good)).Headers.GetValues(CorrelationIdMiddleware.HeaderName)));

        using var bad = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        bad.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, "<script>alert(1)</script>");
        var echoed = Assert.Single((await client.SendAsync(bad)).Headers.GetValues(CorrelationIdMiddleware.HeaderName));
        Assert.DoesNotContain("<", echoed);
    }
}
