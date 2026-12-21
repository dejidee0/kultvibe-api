using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KultVibe.Application.Common;
using KultVibe.Domain.Admin;
using KultVibe.Infrastructure.ExternalServices.Email;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Common;

/// <summary>In-process dispatcher: every registered handler runs; one failing never undoes the saved change.</summary>
public sealed class DomainEvents : IDomainEvents
{
    private readonly IServiceProvider _services;
    private readonly ILogger<DomainEvents> _logger;

    public DomainEvents(IServiceProvider services, ILogger<DomainEvents> logger)
    {
        _services = services; _logger = logger;
    }

    public async Task PublishAsync<TEvent>(TEvent domainEvent, CancellationToken ct = default)
    {
        foreach (var handler in _services.GetServices<IDomainEventHandler<TEvent>>())
        {
            try
            {
                await handler.HandleAsync(domainEvent, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handler {Handler} failed for {Event}", handler.GetType().Name, typeof(TEvent).Name);
            }
        }
    }
}

public sealed class AuditTrail : IAuditTrail
{
    private readonly ApplicationDbContext _db;
    private readonly TimeProvider _time;

    public AuditTrail(ApplicationDbContext db, TimeProvider time)
    {
        _db = db; _time = time;
    }

    public void Record(Guid? actorUserId, string action, string entityType, string? entityId, object? details = null, string? ip = null)
    {
        var json = details is null ? null : JsonSerializer.Serialize(details);
        if (json is { Length: > 4000 }) json = json[..4000];
        _db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Details = json,
            Ip = ip,
            CreatedAt = _time.GetUtcNow().UtcDateTime,
        });
    }
}

/// <summary>Short transactional emails through Brevo (match results, tournament reminders).</summary>
public sealed class BrevoNotificationEmailSender : INotificationEmailSender
{
    private readonly HttpClient _http;
    private readonly BrevoOptions _options;
    private readonly ILogger<BrevoNotificationEmailSender> _logger;

    public BrevoNotificationEmailSender(HttpClient http, IOptions<BrevoOptions> options, ILogger<BrevoNotificationEmailSender> logger)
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

    public async Task SendAsync(string toEmail, string? toName, string subject, string title, string body, string? link, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey)) return;
        var payload = new
        {
            sender = new { email = _options.FromEmail, name = _options.FromName },
            to = new[] { new { email = toEmail, name = toName ?? toEmail } },
            subject,
            htmlContent = NotificationEmailTemplate.Html(title, body, link),
            textContent = NotificationEmailTemplate.Text(title, body, link),
        };
        var response = await _http.PostAsJsonAsync("smtp/email", payload, ct);
        if (!response.IsSuccessStatusCode) _logger.LogError("Brevo notification send failed ({StatusCode})", response.StatusCode);
    }

    public async Task SendMatchAsync(string toEmail, string? toName, string subject, MatchEmailCard card, string? link, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey)) return;
        var payload = new
        {
            sender = new { email = _options.FromEmail, name = _options.FromName },
            to = new[] { new { email = toEmail, name = toName ?? toEmail } },
            subject,
            htmlContent = MatchEmailTemplate.Html(card, link),
            textContent = MatchEmailTemplate.Text(card, link),
        };
        var response = await _http.PostAsJsonAsync("smtp/email", payload, ct);
        if (!response.IsSuccessStatusCode) _logger.LogError("Brevo match email failed ({StatusCode})", response.StatusCode);
    }
}

/// <summary>J9 match email (design board J9EmailMatch): VS card on chalk, yellow button. Every value is HTML-encoded.</summary>
public static class MatchEmailTemplate
{
    public static string Text(MatchEmailCard card, string? link)
        => $"{card.Headline}\n\n{card.Context}\n{card.SideA} VS {card.SideB}\n\n{card.Note}\n\n{(link is null ? string.Empty : $"{card.Button}: https://www.kultvibe.com{link}\n\n")}KultVibe · Lagos, Nigeria";

    public static string Html(MatchEmailCard card, string? link)
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var button = link is null ? string.Empty
            : $"<tr><td style=\"padding:8px 32px 32px;\"><a href=\"https://www.kultvibe.com{E(link)}\" style=\"display:inline-block;padding:17px 28px;background:#FFD800;color:#0C0C0D;font:800 15px Arial,sans-serif;letter-spacing:.04em;text-transform:uppercase;text-decoration:none;\">{E(card.Button)}</a></td></tr>";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{E(card.Headline)}}</title></head>
            <body style="margin:0;padding:0;background:#1A1A1D;color:#F5F5F2;font-family:Inter,Arial,sans-serif;">
              <table role="presentation" width="100%" style="background:#1A1A1D;"><tr><td align="center" style="padding:32px 12px;">
                <table role="presentation" width="100%" style="max-width:600px;background:#0C0C0D;border:1px solid #2A2A2E;">
                  <tr><td style="padding:24px 32px;border-bottom:1px solid #2A2A2E;font:800 24px Arial,sans-serif;letter-spacing:.06em;color:#F5F5F2;">KULTVIBE</td></tr>
                  <tr><td style="padding:32px 32px 8px;font:800 40px/0.95 Arial,sans-serif;text-transform:uppercase;color:#F5F5F2;">{{E(card.Headline)}}</td></tr>
                  <tr><td style="padding:8px 32px;font-size:16px;line-height:1.6;color:#D4D4CF;">{{E(card.Context)}}</td></tr>
                  <tr><td style="padding:8px 32px;">
                    <table role="presentation" width="100%" style="background:#F5F5F2;color:#0C0C0D;"><tr>
                      <td style="padding:18px;font:800 24px Arial,sans-serif;text-transform:uppercase;">{{E(card.SideA)}}</td>
                      <td style="padding:18px 6px;font:800 28px Arial,sans-serif;color:#FF4D2E;text-align:center;">VS</td>
                      <td style="padding:18px;font:800 24px Arial,sans-serif;text-transform:uppercase;text-align:right;">{{E(card.SideB)}}</td>
                    </tr></table>
                  </td></tr>
                  <tr><td style="padding:8px 32px 16px;font-size:14px;line-height:1.6;color:#A3A39E;">{{E(card.Note)}}</td></tr>
                  {{button}}
                  <tr><td style="padding:24px 32px;border-top:1px solid #2A2A2E;font-size:12px;line-height:1.6;color:#6E6E6A;">KultVibe · Lagos, Nigeria<br>You're getting this because you have a KultVibe account. <a href="https://www.kultvibe.com/dashboard/settings" style="color:#6E6E6A;text-decoration:underline;">Email settings</a></td></tr>
                </table>
              </td></tr></table>
            </body></html>
            """;
    }
}

/// <summary>Development only: logs notification emails instead of sending them.</summary>
public sealed class DevelopmentLogNotificationEmailSender : INotificationEmailSender
{
    private readonly ILogger<DevelopmentLogNotificationEmailSender> _logger;
    public DevelopmentLogNotificationEmailSender(ILogger<DevelopmentLogNotificationEmailSender> logger) => _logger = logger;

    public Task SendAsync(string toEmail, string? toName, string subject, string title, string body, string? link, CancellationToken ct = default)
    {
        _logger.LogInformation("DEV EMAIL (notification) to {Email}: {Subject}", toEmail, subject);
        return Task.CompletedTask;
    }
}

internal static class NotificationEmailTemplate
{
    public static string Text(string title, string body, string? link)
        => $"{title}\n\n{body}\n\n{(link is null ? string.Empty : $"Open: https://www.kultvibe.com{link}\n\n")}KultVibe · Lagos, Nigeria";

    public static string Html(string title, string body, string? link)
    {
        var t = WebUtility.HtmlEncode(title);
        var b = WebUtility.HtmlEncode(body);
        var button = link is null ? string.Empty
            : $"<p style=\"margin:24px 0 0;\"><a href=\"https://www.kultvibe.com{WebUtility.HtmlEncode(link)}\" style=\"display:inline-block;padding:14px 22px;background:#FFD800;color:#0C0C0D;font:800 14px Arial,sans-serif;text-transform:uppercase;text-decoration:none;\">Open KultVibe</a></p>";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{t}}</title></head>
            <body style="margin:0;padding:0;background:#0C0C0D;color:#F5F5F2;font-family:Inter,Arial,sans-serif;">
              <table role="presentation" width="100%" style="background:#0C0C0D;"><tr><td align="center" style="padding:40px 16px;">
                <table role="presentation" width="100%" style="max-width:560px;background:#17171A;border:1px solid #2A2A2E;">
                  <tr><td style="padding:28px 32px;border-bottom:1px solid #2A2A2E;font:800 22px Arial,sans-serif;letter-spacing:2px;color:#F5F5F2;">KULTVIBE</td></tr>
                  <tr><td style="padding:32px;">
                    <h1 style="margin:0 0 12px;font:800 28px Arial,sans-serif;text-transform:uppercase;color:#F5F5F2;">{{t}}</h1>
                    <p style="margin:0;font-size:16px;line-height:1.55;color:#D4D4CF;">{{b}}</p>
                    {{button}}
                  </td></tr>
                  <tr><td style="padding:20px 32px;border-top:1px solid #2A2A2E;font-size:12px;color:#6E6E6A;">KultVibe · Lagos, Nigeria</td></tr>
                </table>
              </td></tr></table>
            </body></html>
            """;
    }
}

internal static class Paging
{
    public static async Task<PagedResult<T>> ToPageAsync<T>(this IQueryable<T> query, int page, int pageSize, CancellationToken ct)
    {
        var total = await query.CountAsync(ct);
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<T> { Items = items, Total = total, Page = page, PageSize = pageSize };
    }
}
