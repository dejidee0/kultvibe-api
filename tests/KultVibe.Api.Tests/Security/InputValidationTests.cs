using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Auth;
using KultVibe.Application.Common;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KultVibe.Api.Tests.Security;

/// <summary>C4: server-side validation everywhere, rich-text sanitising, URL allow-lists and upload checks.</summary>
public class InputValidationTests : IClassFixture<KultVibeApiFactory>
{
    private readonly KultVibeApiFactory _factory;
    public InputValidationTests(KultVibeApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("<script>alert(1)</script>Rules", "alert(1)Rules")]
    [InlineData("**Bold** and [site](/compete) and [mail](mailto:a@b.co)", "**Bold** and [site](/compete) and [mail](mailto:a@b.co)")]
    [InlineData("[click](javascript:alert(1))", "click")]
    [InlineData("[x](//evil.example) [y](http://plain.example) [z](https://ok.example)", "x y [z](https://ok.example)")]
    [InlineData("<img src=x onerror=alert(1)>Hi", "Hi")]
    [InlineData("<<script>script>x", "x")]
    [InlineData("a\u202Eb\u0000c\r\nd", "abc\nd")]
    [InlineData("   ", null)]
    public void Rich_text_keeps_only_the_allow_listed_markdown(string input, string? expected)
        => Assert.Equal(expected, RichTextSanitizer.Sanitize(input));

    [Fact]
    public void Images_are_recognised_by_magic_bytes_only()
    {
        Assert.Equal("jpg", ImageSignature.Detect(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.Equal("png", ImageSignature.Detect(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 }));
        Assert.Equal("webp", ImageSignature.Detect("RIFF\0\0\0\0WEBP"u8));
        Assert.Null(ImageSignature.Detect("GIF89a......"u8));
        Assert.Null(ImageSignature.Detect("<svg onload=x>"u8));
        Assert.Null(ImageSignature.Detect(ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=1", true)]
    [InlineData("https://youtu.be/abc", true)]
    [InlineData("https://clips.twitch.tv/abc", true)]
    [InlineData("http://youtube.com/watch?v=1", false)]
    [InlineData("https://youtube.com.evil.example/x", false)]
    [InlineData("https://evilyoutube.com/x", false)]
    [InlineData("https://user:pw@youtube.com/x", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Evidence_links_must_be_https_on_the_allow_list(string url, bool allowed)
        => Assert.Equal(allowed, UrlAllowList.IsAllowed(url, UrlAllowList.EvidenceHosts));

    [Fact]
    public async Task Every_body_endpoint_rejects_oversized_text_without_crashing()
    {
        var admin = await _factory.SharedAdminAsync();
        var long20k = new string('x', 20_000);
        var accepted = new List<string>();
        foreach (var (method, template, bodyType) in BodyEndpoints())
        {
            var url = "/" + System.Text.RegularExpressions.Regex.Replace(template, @"\{(\w+)(:[^}]*)?\}", m => m.Groups[1].Value switch
            {
                "role" => "Referee", "feature" => "x", "handle" => admin.Handle, _ => Guid.NewGuid().ToString(),
            });
            var body = bodyType.GetProperties().Where(p => p.CanWrite || p.SetMethod is not null)
                .Where(p => p.PropertyType == typeof(string) || p.PropertyType == typeof(string[]))
                .ToDictionary(p => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name), p => p.PropertyType == typeof(string) ? (object)long20k : new[] { long20k });
            if (body.Count == 0) continue;
            using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin.Token);
            request.Headers.Add(RequiresClientHeaderAttribute.HeaderName, "web");
            var response = await _factory.CreateHttpsClient().SendAsync(request);
            Assert.True((int)response.StatusCode != 500, $"{method} {template} crashed (500)");
            if (response.IsSuccessStatusCode) accepted.Add($"{method} {template} -> {(int)response.StatusCode}");
        }
        Assert.True(accepted.Count == 0, "Accepted 20,000-character text:\n" + string.Join("\n", accepted));
    }

    [Fact]
    public async Task Bodies_over_one_megabyte_are_refused()
    {
        var content = new StringContent("{\"email\":\"" + new string('a', 1_100_000) + "\"}", Encoding.UTF8, "application/json");
        var response = await _factory.CreateHttpsClient().PostAsync("/api/waitlist", content);
        Assert.True(response.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, response.StatusCode.ToString());
    }

    private IEnumerable<(string Method, string Template, Type Body)> BodyEndpoints()
    {
        _ = _factory.CreateClient();
        foreach (var endpoint in _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            var body = action?.Parameters.FirstOrDefault(p => p.BindingInfo?.BindingSource == BindingSource.Body)?.ParameterType;
            if (body is null) continue;
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>())
                yield return (method, endpoint.RoutePattern.RawText!.TrimStart('/'), body);
        }
    }
}
