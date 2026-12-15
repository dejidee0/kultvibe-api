using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using KultVibe.Shared.Wrappers;

namespace KultVibe.Api.Tests.Infrastructure;

public static class AuthHelpers
{
    public const string Password = "correct horse battery";

    public static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";
    public static string NewHandle() => $"u{Guid.NewGuid():N}"[..16];

    public static Task<HttpResponseMessage> RegisterAsync(this HttpClient client, string email, string password = Password, object? extra = null)
        => client.PostAsJsonAsync("/api/auth/register", extra ?? new { email, password, acceptTerms = true });

    /// <summary>Registers, reads the emailed code and verifies: returns a signed-in session.</summary>
    public static async Task<AuthResponse> SignUpAsync(this HttpClient client, KultVibeApiFactory factory, string? email = null, string password = Password)
    {
        email ??= NewEmail();
        var register = await client.RegisterAsync(email, password);
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        var code = factory.AuthEmail.LatestCode(email) ?? throw new InvalidOperationException("No code was emailed");
        var verify = await client.PostAsJsonAsync("/api/auth/verify-otp", new { email, code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        return (await verify.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>())!.Data!;
    }

    public static async Task<HttpResponseMessage> RefreshAsync(this HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("X-KV-Client", "web");
        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> LogoutAsync(this HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.Add("X-KV-Client", "web");
        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> GetWithTokenAsync(this HttpClient client, string url, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> SendWithTokenAsync(this HttpClient client, HttpMethod method, string url, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    /// <summary>The refresh cookie value currently held by the client, read from Set-Cookie.</summary>
    public static string? RefreshCookieFrom(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';')[0]).Where(v => v.StartsWith("__Host-kv_refresh=")).Select(v => v["__Host-kv_refresh=".Length..]).LastOrDefault()
            : null;

    public static async Task<ApiResponse<T>> BodyAsync<T>(this HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!;

    public static string? LatestReset(this KultVibeApiFactory factory, string email) => factory.AuthEmail.LatestCode(email, OtpPurpose.ResetPassword);
}
