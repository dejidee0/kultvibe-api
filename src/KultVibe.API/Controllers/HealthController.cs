using System.Diagnostics;
using KultVibe.API.Auth;
using KultVibe.API.Security;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KultVibe.API.Controllers;

[ApiController]
[Route("api/health")]
public class HealthController : ControllerBase
{
    /// <summary>Health check for uptime monitoring and post-deploy verification. Public and minimal: no internals.</summary>
    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    public IActionResult Get()
    {
        return Ok(ApiResponse<object>.SuccessResponse(new
        {
            status = "healthy",
            timestamp = DateTime.UtcNow
        }));
    }

    /// <summary>Same check for uptime monitors that send HEAD: 200 with no body.</summary>
    [HttpHead]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Head() => Ok();

    /// <summary>
    /// Readiness (admin only, F3): the database answers a query and no migration is pending.
    /// 503 when it is not ready. Never includes connection strings, hostnames or keys.
    /// </summary>
    [HttpGet("ready")]
    [Authorize(Policy = AuthPolicies.Admin)]
    [ProducesResponseType(typeof(ApiResponse<ReadinessDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<ReadinessDto>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Ready([FromServices] ApplicationDbContext db, [FromServices] IConfiguration config, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        bool database;
        int pending = 0;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            database = await db.Database.CanConnectAsync(timeout.Token)
                       && await db.Users.AsNoTracking().Select(u => u.Id).Take(1).CountAsync(timeout.Token) >= 0;
            if (database) pending = (await db.Database.GetPendingMigrationsAsync(timeout.Token)).Count();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            database = false;
        }
        watch.Stop();

        var dto = new ReadinessDto
        {
            Status = database && pending == 0 ? "ready" : "not-ready",
            Database = database ? "ok" : "unreachable",
            DatabaseMs = (int)watch.ElapsedMilliseconds,
            PendingMigrations = pending,
            CloudflareOnly = config.GetValue<bool>("Features:CloudflareOnly"),
            Turnstile = config.GetValue<bool>("Features:Turnstile"),
            Sentry = SentrySetup.IsEnabled(config),
            Release = SentrySetup.ReleaseName(config),
            Timestamp = DateTime.UtcNow,
        };
        return dto.Status == "ready"
            ? Ok(ApiResponse<ReadinessDto>.SuccessResponse(dto))
            : StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiResponse<ReadinessDto> { Success = false, Message = "Not ready", Data = dto });
    }
}

public sealed class ReadinessDto
{
    public string Status { get; init; } = "ready";
    public string Database { get; init; } = "ok";
    public int DatabaseMs { get; init; }
    public int PendingMigrations { get; init; }
    public bool CloudflareOnly { get; init; }
    public bool Turnstile { get; init; }
    public bool Sentry { get; init; }
    public string Release { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; }
}
