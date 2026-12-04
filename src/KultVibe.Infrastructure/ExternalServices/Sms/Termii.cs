using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KultVibe.Application.Common;
using KultVibe.Application.Identity;
using KultVibe.Domain.Admin;
using KultVibe.Domain.Exceptions;
using KultVibe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.ExternalServices.Sms;

/// <summary>Termii settings. Bound from "Termii". Values come from user-secrets locally and the server config in production.</summary>
public sealed class TermiiOptions
{
    public const string SectionName = "Termii";
    public string ApiKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    /// <summary>Approved sender ID. Empty until CAC registration; phone verification stays off until then.</summary>
    public string SenderId { get; set; } = string.Empty;
    /// <summary>"dnd" reaches numbers on Do-Not-Disturb (must be activated on the Termii account).</summary>
    public string Channel { get; set; } = "dnd";
    public int TimeoutSeconds { get; set; } = 10;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(SenderId);
}

/// <summary>
/// Termii "Send message" API (POST {BaseUrl}/api/sms/send). Retries only on 5xx and network timeouts,
/// at most twice. Never logs the message text, the code or the full number.
/// </summary>
public sealed class TermiiSmsSender : ISmsSender
{
    private const int MaxAttempts = 3;
    private readonly HttpClient _http;
    private readonly TermiiOptions _options;
    private readonly ILogger<TermiiSmsSender> _logger;
    private readonly Func<int, TimeSpan> _backoff;

    public TermiiSmsSender(HttpClient http, IOptions<TermiiOptions> options, ILogger<TermiiSmsSender> logger)
        : this(http, options, logger, attempt => TimeSpan.FromMilliseconds(300 * attempt)) { }

    public TermiiSmsSender(HttpClient http, IOptions<TermiiOptions> options, ILogger<TermiiSmsSender> logger, Func<int, TimeSpan> backoff)
    {
        _http = http; _options = options.Value; _logger = logger; _backoff = backoff;
        _http.Timeout = TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 2, 60));
    }

    public async Task<SmsSendResult> SendAsync(string phone234, string message, CancellationToken ct = default)
    {
        if (!_options.IsConfigured) throw new InvalidOperationException("Termii is not configured");
        var to = PhoneNumbers.Normalise(phone234) ?? throw new ArgumentException("Phone must be a Nigerian mobile number", nameof(phone234));
        var url = _options.BaseUrl.TrimEnd('/') + "/api/sms/send";
        var masked = PhoneNumbers.Mask(to);

        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await _http.PostAsJsonAsync(url, new
                {
                    api_key = _options.ApiKey,
                    to,
                    from = _options.SenderId,
                    sms = message,
                    type = "plain",
                    channel = _options.Channel,
                }, ct);

                if (response.IsSuccessStatusCode)
                {
                    var messageId = await ReadMessageIdAsync(response, ct);
                    _logger.LogInformation("Termii accepted SMS to {Phone} (message {MessageId})", masked, messageId);
                    return new SmsSendResult(true, messageId);
                }
                if ((int)response.StatusCode < 500 || attempt >= MaxAttempts)
                {
                    _logger.LogError("Termii rejected SMS to {Phone} ({Status})", masked, (int)response.StatusCode);
                    return new SmsSendResult(false, null);
                }
                _logger.LogWarning("Termii {Status} for {Phone}; retrying", (int)response.StatusCode, masked);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < MaxAttempts)
            {
                _logger.LogWarning("Termii timed out for {Phone}; retrying", masked);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                _logger.LogWarning("Termii request failed for {Phone} ({Error}); retrying", masked, ex.HttpRequestError);
            }
            finally
            {
                response?.Dispose();
            }
            await Task.Delay(_backoff(attempt), ct);
        }
    }

    private static async Task<string?> ReadMessageIdAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return Id(doc.RootElement, "message_id_str") ?? Id(doc.RootElement, "message_id");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Id(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;
}

/// <summary>Stands in when Termii is not configured (local, tests, production before the sender ID): sends nothing.</summary>
public sealed class DisabledSmsSender : ISmsSender
{
    private readonly ILogger<DisabledSmsSender> _logger;
    public DisabledSmsSender(ILogger<DisabledSmsSender> logger) => _logger = logger;

    public Task<SmsSendResult> SendAsync(string phone234, string message, CancellationToken ct = default)
    {
        _logger.LogWarning("SMS not sent to {Phone}: Termii is not configured", PhoneNumbers.Mask(phone234));
        return Task.FromResult(new SmsSendResult(false, null));
    }
}

public enum WebhookOutcome
{
    Stored,
    Duplicate,
    Unauthorized,
}

public interface ITermiiWebhookHandler
{
    Task<WebhookOutcome> HandleAsync(byte[] body, string? signature, CancellationToken ct = default);
}

/// <summary>
/// Delivery reports: X-Termii-Signature must be the HMAC-SHA512 of the raw body with the webhook secret
/// (hex or base64), compared in constant time. Each (message, status) is stored once; the matching
/// phone OTP record gets the latest status.
/// </summary>
public sealed class TermiiWebhookHandler : ITermiiWebhookHandler
{
    private readonly ApplicationDbContext _db;
    private readonly TermiiOptions _options;
    private readonly TimeProvider _time;

    public TermiiWebhookHandler(ApplicationDbContext db, IOptions<TermiiOptions> options, TimeProvider time)
    {
        _db = db; _options = options.Value; _time = time;
    }

    public static bool SignatureValid(byte[] body, string? signature, string secret)
    {
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrEmpty(secret)) return false;
        var expected = HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), body);
        var provided = Decode(signature.Trim());
        return provided is not null && CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    private static byte[]? Decode(string value)
    {
        if (value.Length == 128 && value.All(Uri.IsHexDigit))
        {
            try { return Convert.FromHexString(value); } catch (FormatException) { return null; }
        }
        var buffer = new byte[64];
        return Convert.TryFromBase64String(value, buffer, out var written) && written == 64 ? buffer : null;
    }

    public async Task<WebhookOutcome> HandleAsync(byte[] body, string? signature, CancellationToken ct = default)
    {
        if (!SignatureValid(body, signature, _options.WebhookSecret)) return WebhookOutcome.Unauthorized;

        string? messageId, status;
        try
        {
            using var doc = JsonDocument.Parse(body);
            messageId = TermiiSmsSender.Id(doc.RootElement, "message_id") ?? TermiiSmsSender.Id(doc.RootElement, "id");
            status = doc.RootElement.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch (JsonException)
        {
            throw new ValidationException("Body must be JSON");
        }
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(status)) throw new ValidationException("message_id and status are required");
        messageId = messageId.Length > 100 ? messageId[..100] : messageId;
        status = status.Length > 60 ? status[..60] : status;

        if (await _db.SmsDeliveryEvents.AnyAsync(e => e.Provider == "termii" && e.MessageId == messageId && e.Status == status, ct))
            return WebhookOutcome.Duplicate;

        var now = _time.GetUtcNow().UtcDateTime;
        var otp = await _db.OtpCodes.FirstOrDefaultAsync(o => o.ProviderMessageId == messageId, ct);
        _db.SmsDeliveryEvents.Add(new SmsDeliveryEvent { Provider = "termii", MessageId = messageId, Status = status, OtpCodeId = otp?.Id, ReceivedAt = now });
        if (otp is not null)
        {
            otp.DeliveryStatus = status;
            otp.DeliveryUpdatedAt = now;
        }
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The same report arrived twice at once; the unique index kept one.
            return WebhookOutcome.Duplicate;
        }
        return WebhookOutcome.Stored;
    }
}
