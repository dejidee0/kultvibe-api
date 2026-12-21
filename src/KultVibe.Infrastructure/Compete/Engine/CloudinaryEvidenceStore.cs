using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Domain.Exceptions;
using KultVibe.Infrastructure.Profiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>
/// A10: match evidence lives in Cloudinary's "authenticated" delivery type, so it is never publicly
/// reachable. Uploads are signed (folder, id, formats, metadata-stripping transformation, phash), checked
/// on submit (type, size, magic bytes) and shown through private download links that expire in minutes.
/// </summary>
public sealed class CloudinaryEvidenceStore : IEvidenceStore
{
    public const string DeliveryType = "authenticated";
    public const string UploadTransformation = "c_limit,w_2560,h_2560";
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly CloudinaryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CloudinaryEvidenceStore> _logger;

    public CloudinaryEvidenceStore(HttpClient http, IOptions<CloudinaryOptions> options, TimeProvider time, ILogger<CloudinaryEvidenceStore> logger)
    {
        _http = http; _options = options.Value; _time = time; _logger = logger;
        _http.BaseAddress ??= new Uri("https://api.cloudinary.com/v1_1/");
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.CloudName) && !string.IsNullOrWhiteSpace(_options.ApiKey) && !string.IsNullOrWhiteSpace(_options.ApiSecret);

    public string FolderFor(Guid matchId, Guid userId) => $"kultvibe/evidence/{matchId:N}/{userId:N}";

    public EvidenceUploadSignatureDto CreateSignature(Guid matchId, Guid userId)
    {
        if (!IsConfigured) throw new BusinessRuleException("Evidence uploads are not available right now");
        var folder = FolderFor(matchId, userId);
        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds();
        var publicId = Guid.NewGuid().ToString("N");
        var formats = string.Join(",", CloudinaryApi.ImageFormats);
        var signature = CloudinaryApi.Sign(_options, new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["allowed_formats"] = formats, ["folder"] = folder, ["phash"] = "true", ["public_id"] = publicId, ["timestamp"] = timestamp.ToString(),
            ["transformation"] = UploadTransformation, ["type"] = DeliveryType,
        });
        return new EvidenceUploadSignatureDto
        {
            UploadUrl = $"https://api.cloudinary.com/v1_1/{_options.CloudName}/image/upload", ApiKey = _options.ApiKey, Timestamp = timestamp,
            Signature = signature, Folder = folder, PublicId = publicId, AllowedFormats = formats, MaxBytes = _options.MaxEvidenceBytes,
            Transformation = UploadTransformation, Type = DeliveryType, Phash = "true",
        };
    }

    private sealed class Resource
    {
        [JsonPropertyName("bytes")] public long Bytes { get; set; }
        [JsonPropertyName("format")] public string? Format { get; set; }
        [JsonPropertyName("version")] public long Version { get; set; }
        [JsonPropertyName("phash")] public string? Phash { get; set; }
    }

    public async Task<StoredEvidence> VerifyAsync(string publicId, CancellationToken ct = default)
    {
        if (!IsConfigured) throw new BusinessRuleException("Evidence uploads are not available right now");
        if (publicId.Length > 200 || publicId.Contains("..")) throw new ValidationException("That upload does not belong to this match");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_options.CloudName}/resources/image/{DeliveryType}/{Uri.EscapeDataString(publicId).Replace("%2F", "/")}?phash=true");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:{_options.ApiSecret}")));
        using var res = await _http.SendAsync(req, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) throw new ValidationException("Screenshot not found. Upload it again.");
        res.EnsureSuccessStatusCode();
        var r = await res.Content.ReadFromJsonAsync<Resource>(cancellationToken: ct) ?? throw new ValidationException("Screenshot not found. Upload it again.");
        var format = r.Format?.ToLowerInvariant() == "jpeg" ? "jpg" : r.Format?.ToLowerInvariant();
        if (format is null || !CloudinaryApi.ImageFormats.Contains(format) || r.Bytes <= 0 || r.Bytes > _options.MaxEvidenceBytes || !await HasImageSignatureAsync(publicId, format, ct))
        {
            await DestroyAsync(publicId, ct);
            throw new ValidationException($"Screenshots must be JPG, PNG or WebP images up to {_options.MaxEvidenceBytes / (1024 * 1024)} MB");
        }
        return new StoredEvidence(publicId, format, r.Bytes, r.Version, string.IsNullOrWhiteSpace(r.Phash) ? null : r.Phash.Trim().ToLowerInvariant());
    }

    /// <summary>Private download link: signed, scoped to one file and expiring after <see cref="LinkLifetime"/>.</summary>
    public (string Url, DateTime ExpiresAt) SignedUrl(string publicId, string format)
    {
        if (!IsConfigured) return (string.Empty, _time.GetUtcNow().UtcDateTime);
        var now = _time.GetUtcNow();
        var expires = now.Add(LinkLifetime);
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["expires_at"] = expires.ToUnixTimeSeconds().ToString(), ["format"] = format, ["public_id"] = publicId,
            ["timestamp"] = now.ToUnixTimeSeconds().ToString(), ["type"] = DeliveryType,
        };
        var signature = CloudinaryApi.Sign(_options, parameters);
        var query = string.Join("&", parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"))
                    + $"&api_key={Uri.EscapeDataString(_options.ApiKey)}&signature={signature}";
        return ($"https://api.cloudinary.com/v1_1/{_options.CloudName}/image/download?{query}", expires.UtcDateTime);
    }

    private async Task<bool> HasImageSignatureAsync(string publicId, string format, CancellationToken ct)
    {
        try
        {
            var (url, _) = SignedUrl(publicId, format);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, ImageSignature.BytesNeeded - 1);
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return false;
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var head = new byte[ImageSignature.BytesNeeded];
            var read = 0;
            while (read < head.Length && await stream.ReadAsync(head.AsMemory(read), ct) is var n and > 0) read += n;
            return ImageSignature.Detect(head.AsSpan(0, read)) == format;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Evidence magic-byte check failed to download");
            return false;
        }
    }

    private async Task DestroyAsync(string publicId, CancellationToken ct)
    {
        var timestamp = _time.GetUtcNow().ToUnixTimeSeconds().ToString();
        var signature = CloudinaryApi.Sign(_options, new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["public_id"] = publicId, ["timestamp"] = timestamp, ["type"] = DeliveryType,
        });
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["public_id"] = publicId, ["timestamp"] = timestamp, ["type"] = DeliveryType, ["api_key"] = _options.ApiKey, ["signature"] = signature,
        });
        try { using var _ = await _http.PostAsync($"{_options.CloudName}/image/destroy", content, ct); }
        catch (HttpRequestException ex) { _logger.LogWarning(ex, "Could not delete rejected evidence"); }
    }
}
