using KultVibe.Application.Common;
using KultVibe.Application.Profiles;
using KultVibe.Domain.Compete;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Constants;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

namespace KultVibe.API.Realtime;

/// <summary>
/// /hubs/kultvibe. A signed-in connection joins its own group, user:{id}. Prompt 6 adds groups the client
/// asks to join (tournament:{id}, match:{id}, referees, dispute:{id}); every join is checked on the server
/// and a refused join returns false. The server pushes; clients send nothing else.
/// </summary>
[Authorize(Policy = KultVibe.API.Auth.AuthPolicies.SignedIn)]
public sealed class KultVibeHub : Hub
{
    public const string Path = "/hubs/kultvibe";
    public static string UserGroup(Guid userId) => RealtimeGroups.User(userId);

    private readonly KultVibe.Infrastructure.Compete.Engine.RealtimeAccess _access;
    private readonly IAuthorizationService _authorization;

    public KultVibeHub(KultVibe.Infrastructure.Compete.Engine.RealtimeAccess access, IAuthorizationService authorization)
    {
        _access = access; _authorization = authorization;
    }

    private Guid? UserId => Guid.TryParse(Context.User?.FindFirst("sub")?.Value, out var id) ? id : null;

    public override async Task OnConnectedAsync()
    {
        if (UserId is { } id)
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(id));
        else
            Context.Abort();
        await base.OnConnectedAsync();
    }

    private async Task<bool> JoinAsync(string group, Func<Guid, Task<bool>> allowed)
    {
        if (UserId is not { } id || !await allowed(id)) return false;
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        return true;
    }

    public Task<bool> JoinTournament(Guid tournamentId)
        => JoinAsync(RealtimeGroups.Tournament(tournamentId), id => _access.CanJoinTournamentAsync(id, tournamentId, Context.ConnectionAborted));

    public Task LeaveTournament(Guid tournamentId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Tournament(tournamentId));

    public Task<bool> JoinMatch(Guid matchId)
        => JoinAsync(RealtimeGroups.Match(matchId), id => _access.CanJoinMatchAsync(id, matchId, Context.ConnectionAborted));

    public Task LeaveMatch(Guid matchId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Match(matchId));

    /// <summary>Referee policy (role and fresh MFA in the token) and the role in the database.</summary>
    public Task<bool> JoinReferees()
        => JoinAsync(RealtimeGroups.Referees, async id =>
            (await _authorization.AuthorizeAsync(Context.User!, KultVibe.API.Auth.AuthPolicies.Referee)).Succeeded
            && await _access.CanJoinRefereesAsync(id, Context.ConnectionAborted));

    public Task LeaveReferees() => Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Referees);

    public Task<bool> JoinDispute(Guid disputeId)
        => JoinAsync(RealtimeGroups.Dispute(disputeId), async id =>
            (await _authorization.AuthorizeAsync(Context.User!, KultVibe.API.Auth.AuthPolicies.Referee)).Succeeded
            && await _access.CanJoinDisputeAsync(id, disputeId, Context.ConnectionAborted));

    public Task LeaveDispute(Guid disputeId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Dispute(disputeId));
}

public sealed class SignalRRealtimePublisher : IRealtimePublisher
{
    private readonly IHubContext<KultVibeHub> _hub;
    public SignalRRealtimePublisher(IHubContext<KultVibeHub> hub) => _hub = hub;

    public Task ToUserAsync(Guid userId, string method, object payload, CancellationToken ct = default)
        => _hub.Clients.Group(KultVibeHub.UserGroup(userId)).SendAsync(method, payload, ct);

    public Task ToGroupAsync(string group, string method, object payload, CancellationToken ct = default)
        => _hub.Clients.Group(group).SendAsync(method, payload, ct);
}

/// <summary>Delivers tournament engine events (notifications, emails, realtime) after the change commits.</summary>
public sealed class EngineEventDispatcherService : BackgroundService
{
    private readonly KultVibe.Infrastructure.Compete.Engine.EngineEventQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<EngineEventDispatcherService> _logger;

    public EngineEventDispatcherService(KultVibe.Infrastructure.Compete.Engine.EngineEventQueue queue, IServiceScopeFactory scopes, ILogger<EngineEventDispatcherService> logger)
    {
        _queue = queue; _scopes = scopes; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _queue.RunAsync(_scopes, _logger, stoppingToken); }
        catch (OperationCanceledException) { }
    }
}

/// <summary>Every minute: the tournament engine's timers (registration, check-in, response and no-show windows, dispute SLA).</summary>
public sealed class TournamentClockService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<TournamentClockService> _logger;

    public TournamentClockService(IServiceScopeFactory scopes, ILogger<TournamentClockService> logger)
    {
        _scopes = scopes; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<KultVibe.Infrastructure.Compete.Engine.TournamentClock>().RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Tournament clock failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}

/// <summary>Every 15 minutes: remind registered players (in-app and email) about tournaments starting within 24 hours.</summary>
public sealed class TournamentReminderService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<TournamentReminderService> _logger;

    public TournamentReminderService(IServiceScopeFactory scopes, TimeProvider time, ILogger<TournamentReminderService> logger)
    {
        _scopes = scopes; _time = time; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogError(ex, "Tournament reminders failed"); }
            try { await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationService>();
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await db.TournamentRegistrations
            .Join(db.Tournaments, r => r.TournamentId, t => t.Id, (r, t) => new { R = r, T = t })
            .Where(x => x.R.ReminderSentAt == null && x.T.StartsAt > now && x.T.StartsAt <= now.AddHours(24)
                        && TournamentLifecycle.Active.Contains(x.T.Status))
            .Take(200).ToListAsync(ct);
        foreach (var x in due)
        {
            x.R.ReminderSentAt = now;
            await db.SaveChangesAsync(ct);
            await notifications.NotifyAsync(x.R.UserId, "TournamentReminder", $"Starting soon: {x.T.Title}",
                $"{x.T.Title} ({x.T.Game}) starts {x.T.StartsAt:ddd d MMM, HH:mm} UTC. Be ready on time.", $"/compete/{x.T.Id}", email: true, ct);
        }
        return due.Count;
    }
}

public static class RealtimeModule
{
    /// <summary>SignalR, the realtime publisher, the reminder job and the per-IP limits for the new endpoints.</summary>
    public static WebApplicationBuilder AddPhase2Module(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddSignalR();
        services.AddSingleton<IRealtimePublisher, SignalRRealtimePublisher>();
        if (builder.Configuration.GetValue("Jobs:TournamentReminders", true))
            services.AddHostedService<TournamentReminderService>();
        if (builder.Configuration.GetValue("Jobs:TournamentClock", true))
            services.AddHostedService<TournamentClockService>();
        if (builder.Configuration.GetValue("Engine:BackgroundEvents", true))
            services.AddHostedService<EngineEventDispatcherService>();

        // Development only, same switch as the auth codes: write match-result and reminder emails
        // to the log instead of sending them through Brevo.
        if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Email:DevelopmentLogSender"))
            services.AddSingleton<INotificationEmailSender, KultVibe.Infrastructure.Common.DevelopmentLogNotificationEmailSender>();

        // Browsers cannot set headers on WebSocket upgrades: the hub accepts the token as ?access_token=.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            var inner = options.Events?.OnMessageReceived;
            options.Events ??= new JwtBearerEvents();
            options.Events.OnMessageReceived = async context =>
            {
                if (inner is not null) await inner(context);
                var token = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments(KultVibeHub.Path))
                    context.Token = token;
            };
        });

        services.Configure<RateLimiterOptions>(options =>
        {
            AddIpPolicy(options, RateLimitPolicies.Search, 60, TimeSpan.FromMinutes(1));
            AddIpPolicy(options, RateLimitPolicies.PhoneOtp, 10, TimeSpan.FromMinutes(15));
            AddIpPolicy(options, RateLimitPolicies.Webhook, 300, TimeSpan.FromMinutes(1));
            // Per signed-in user (per IP only for the rare anonymous caller).
            options.AddPolicy(RateLimitPolicies.UserWrite, context => KultVibe.API.Auth.GlobalRateLimits.PerUserOrIp(context, 120, TimeSpan.FromMinutes(15)));
            AddIpPolicy(options, RateLimitPolicies.PublicRead, 300, TimeSpan.FromMinutes(1));
        });
        return builder;
    }

    private static void AddIpPolicy(RateLimiterOptions options, string name, int limit, TimeSpan window)
        => options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = window, QueueLimit = 0, AutoReplenishment = true }));
}
