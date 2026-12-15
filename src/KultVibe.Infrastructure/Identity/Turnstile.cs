using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Identity;

/// <summary>Cloudflare Turnstile. Bound from "Turnstile"; checked only while Features:Turnstile is true.</summary>
public sealed class TurnstileOptions
{
    public const string SectionName = "Turnstile";
    /// <summary>Public; the web app uses the same value as NEXT_PUBLIC_TURNSTILE_SITE_KEY.</summary>
    public string SiteKey { get; set; } = string.Empty;
    /// <summary>Server-side secret for siteverify. Never sent to the browser.</summary>
    public string SecretKey { get; set; } = string.Empty;
    public string VerifyUrl { get; set; } = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
}

public interface ITurnstileVerifier
{
    /// <summary>True only when Cloudflare confirms the token (single use, about 5 minutes).</summary>
    Task<bool> VerifyAsync(string token, string? remoteIp, CancellationToken ct = default);
}

/// <summary>Server-side check of a Turnstile token. Fails closed: if Cloudflare cannot be reached, the request is refused.</summary>
public sealed class CloudflareTurnstileVerifier : ITurnstileVerifier
{
    private readonly HttpClient _http;
    private readonly TurnstileOptions _options;
    private readonly ILogger<CloudflareTurnstileVerifier> _logger;

    public CloudflareTurnstileVerifier(HttpClient http, IOptions<TurnstileOptions> options, ILogger<CloudflareTurnstileVerifier> logger)
    {
        _http = http; _options = options.Value; _logger = logger;
    }

    private sealed class SiteVerifyResponse
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("error-codes")] public string[]? ErrorCodes { get; set; }
    }

    public async Task<bool> VerifyAsync(string token, string? remoteIp, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048 || string.IsNullOrWhiteSpace(_options.SecretKey)) return false;
        var form = new Dictionary<string, string> { ["secret"] = _options.SecretKey, ["response"] = token };
        if (!string.IsNullOrWhiteSpace(remoteIp)) form["remoteip"] = remoteIp;
        try
        {
            using var response = await _http.PostAsync(_options.VerifyUrl, new FormUrlEncodedContent(form), ct);
            var body = await response.Content.ReadFromJsonAsync<SiteVerifyResponse>(cancellationToken: ct);
            if (body?.Success == true) return true;
            _logger.LogWarning("Turnstile rejected a token ({Errors})", string.Join(",", body?.ErrorCodes ?? Array.Empty<string>()));
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogError("Turnstile verification unavailable ({Error})", ex.GetType().Name);
            return false;
        }
    }
}
