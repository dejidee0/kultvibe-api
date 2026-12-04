using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.ExternalServices.Email;

/// <summary>Sends one-time codes through Brevo (copy from the J7 email board).</summary>
public sealed class BrevoAuthEmailSender : IAuthEmailSender
{
    private readonly HttpClient _http;
    private readonly BrevoOptions _options;
    private readonly ILogger<BrevoAuthEmailSender> _logger;

    public BrevoAuthEmailSender(HttpClient http, IOptions<BrevoOptions> options, ILogger<BrevoAuthEmailSender> logger)
    {
        _http = http; _options = options.Value; _logger = logger;
        _http.BaseAddress ??= new Uri("https://api.brevo.com/v3/");
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _http.DefaultRequestHeaders.Remove("api-key");
            _http.DefaultRequestHeaders.Add("api-key", _options.ApiKey);
        }
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task SendOtpAsync(string toEmail, string? handle, string code, OtpPurpose purpose, CancellationToken ct = default)
    {
        var (subject, title, intro) = OtpEmailTemplate.Copy(purpose);
        var payload = new
        {
            sender = new { email = _options.FromEmail, name = _options.FromName },
            to = new[] { new { email = toEmail, name = handle ?? toEmail } },
            subject,
            htmlContent = OtpEmailTemplate.Html(title, intro, code),
            textContent = OtpEmailTemplate.Text(title, intro, code),
        };
        var response = await _http.PostAsJsonAsync("smtp/email", payload, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Brevo OTP send failed ({StatusCode})", response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
    }
}

/// <summary>
/// Development only: writes the code to the API log instead of sending email, so the full
/// register -> verify flow can be exercised locally without Brevo. Never registered outside
/// the Development environment (see Program.cs).
/// </summary>
public sealed class DevelopmentLogAuthEmailSender : IAuthEmailSender
{
    private readonly ILogger<DevelopmentLogAuthEmailSender> _logger;
    public DevelopmentLogAuthEmailSender(ILogger<DevelopmentLogAuthEmailSender> logger) => _logger = logger;

    public Task SendOtpAsync(string toEmail, string? handle, string code, OtpPurpose purpose, CancellationToken ct = default)
    {
        _logger.LogWarning("DEV EMAIL ({Purpose}) to {Email}: code {Code}", purpose, toEmail, code);
        return Task.CompletedTask;
    }
}

internal static class OtpEmailTemplate
{
    public static (string Subject, string Title, string Intro) Copy(OtpPurpose purpose) => purpose switch
    {
        OtpPurpose.ResetPassword => ("Your KultVibe reset code", "Reset your password", "Enter this code to choose a new password. It expires in 10 minutes."),
        _ => ("Your KultVibe code", "Your login code", "Enter this code to finish signing in. It expires in 10 minutes."),
    };

    public static string Text(string title, string intro, string code) =>
        $"{title}\n\n{intro}\n\n{code}\n\nDidn't ask for this? Ignore this email and your account stays locked. Never share this code, not even with KultVibe staff.\n\nKultVibe · Lagos, Nigeria";

    public static string Html(string title, string intro, string code)
    {
        var t = WebUtility.HtmlEncode(title);
        var i = WebUtility.HtmlEncode(intro);
        var c = WebUtility.HtmlEncode(code);
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="color-scheme" content="dark"><title>{{t}}</title></head>
            <body style="margin:0;padding:0;background:#0C0C0D;color:#F5F5F2;font-family:Inter,Arial,sans-serif;">
              <table role="presentation" width="100%" style="background:#0C0C0D;"><tr><td align="center" style="padding:40px 16px;">
                <table role="presentation" width="100%" style="max-width:560px;background:#17171A;border:1px solid #2A2A2E;">
                  <tr><td style="padding:28px 32px;border-bottom:1px solid #2A2A2E;font:800 22px Arial,sans-serif;letter-spacing:2px;color:#F5F5F2;">KULTVIBE</td></tr>
                  <tr><td style="padding:32px;">
                    <h1 style="margin:0 0 12px;font:800 32px Arial,sans-serif;text-transform:uppercase;color:#F5F5F2;">{{t}}</h1>
                    <p style="margin:0 0 24px;font-size:16px;line-height:1.55;color:#D4D4CF;">{{i}}</p>
                    <div style="margin:0 0 24px;padding:20px;background:#0C0C0D;border:2px solid #FFD800;text-align:center;font:800 40px 'Courier New',monospace;letter-spacing:12px;color:#FFD800;">{{c}}</div>
                    <p style="margin:0;font-size:14px;line-height:1.55;color:#A3A39E;">Didn't ask for this? Ignore this email and your account stays locked. Never share this code, not even with KultVibe staff.</p>
                  </td></tr>
                  <tr><td style="padding:20px 32px;border-top:1px solid #2A2A2E;font-size:12px;color:#6E6E6A;">KultVibe · Lagos, Nigeria</td></tr>
                </table>
              </td></tr></table>
            </body></html>
            """;
    }
}
