using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;

namespace KultVibe.Infrastructure.Identity;

/// <summary>Google: authorization code + PKCE, then the OpenID userinfo endpoint.</summary>
public sealed class GoogleOAuthClient : IOAuthProviderClient
{
    private readonly HttpClient _http;
    public GoogleOAuthClient(HttpClient http) => _http = http;

    public ExternalProvider Provider => ExternalProvider.Google;

    public string BuildAuthorizeUrl(OAuthClient client, string redirectUri, string state, string codeChallenge)
        => "https://accounts.google.com/o/oauth2/v2/auth?" + Query(new()
        {
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = "openid email profile",
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account",
        });

    public async Task<ExternalIdentity> ExchangeCodeAsync(OAuthClient client, string redirectUri, string code, string codeVerifier, CancellationToken ct = default)
    {
        var accessToken = await OAuthHttp.ExchangeAsync(_http, "https://oauth2.googleapis.com/token", client, redirectUri, code, codeVerifier, ct);
        using var doc = await OAuthHttp.GetJsonAsync(_http, "https://openidconnect.googleapis.com/v1/userinfo", accessToken, ct);
        var root = doc.RootElement;
        return new ExternalIdentity(
            root.GetProperty("sub").GetString()!,
            root.TryGetProperty("email", out var e) ? e.GetString() : null,
            root.TryGetProperty("email_verified", out var v) && v.ValueKind == JsonValueKind.True,
            root.TryGetProperty("name", out var n) ? n.GetString() : null);
    }

    internal static string Query(Dictionary<string, string> values)
        => string.Join("&", values.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
}

/// <summary>Discord: authorization code + PKCE, then /users/@me (identify + email scopes).</summary>
public sealed class DiscordOAuthClient : IOAuthProviderClient
{
    private readonly HttpClient _http;
    public DiscordOAuthClient(HttpClient http) => _http = http;

    public ExternalProvider Provider => ExternalProvider.Discord;

    public string BuildAuthorizeUrl(OAuthClient client, string redirectUri, string state, string codeChallenge)
        => "https://discord.com/oauth2/authorize?" + GoogleOAuthClient.Query(new()
        {
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = "identify email",
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["prompt"] = "none",
        });

    public async Task<ExternalIdentity> ExchangeCodeAsync(OAuthClient client, string redirectUri, string code, string codeVerifier, CancellationToken ct = default)
    {
        var accessToken = await OAuthHttp.ExchangeAsync(_http, "https://discord.com/api/oauth2/token", client, redirectUri, code, codeVerifier, ct);
        using var doc = await OAuthHttp.GetJsonAsync(_http, "https://discord.com/api/users/@me", accessToken, ct);
        var root = doc.RootElement;
        return new ExternalIdentity(
            root.GetProperty("id").GetString()!,
            root.TryGetProperty("email", out var e) ? e.GetString() : null,
            root.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True,
            root.TryGetProperty("global_name", out var n) ? n.GetString() : null);
    }
}

internal static class OAuthHttp
{
    public static async Task<string> ExchangeAsync(HttpClient http, string tokenUrl, OAuthClient client, string redirectUri, string code, string verifier, CancellationToken ct)
    {
        using var response = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = client.ClientId,
            ["client_secret"] = client.ClientSecret,
            ["code_verifier"] = verifier,
        }), ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        return body.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("No access token in provider response");
    }

    public static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}
