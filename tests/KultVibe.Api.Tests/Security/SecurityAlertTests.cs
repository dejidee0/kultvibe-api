using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.API.Security;
using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KultVibe.Api.Tests.Security;

/// <summary>F2: admins are emailed on new admin sign-ins, role changes, webhook signature failures and spikes.</summary>
public class SecurityAlertTests
{
    public sealed record Alert(string Kind, string Subject, string Detail, string? Key);

    public sealed class AlertSink : ISecurityAlerts
    {
        public ConcurrentQueue<Alert> Raised { get; } = new();
        public Task RaiseAsync(string kind, string subject, string detail, string? dedupeKey = null, CancellationToken ct = default)
        {
            Raised.Enqueue(new Alert(kind, subject, detail, dedupeKey));
            return Task.CompletedTask;
        }
        public async Task<Alert[]> WaitForAsync(string kind, int atLeast = 1)
        {
            for (var i = 0; i < 50 && Raised.Count(a => a.Kind == kind) < atLeast; i++) await Task.Delay(100);
            return Raised.Where(a => a.Kind == kind).ToArray();
        }
    }

    private sealed class LowThresholds : ISecuritySettings
    {
        private static readonly SecuritySettingsDto Values = new()
        {
            SmsDailyCap = 100, FailedLoginThreshold = 3, Unauthorized401Threshold = 4, Forbidden403Threshold = 1000, TooMany429Threshold = 1000, WindowMinutes = 10,
        };
        public Task<SecuritySettingsDto> GetAsync(CancellationToken ct = default) => Task.FromResult(Values);
        public Task<SecuritySettingsDto> UpdateAsync(UpdateSecuritySettingsRequest request, AdminActor actor, CancellationToken ct = default) => Task.FromResult(Values);
    }

    public sealed class AlertFactory : KultVibeApiFactory
    {
        public AlertSink Alerts { get; } = new();
        public bool LowSpikeThresholds { get; init; }
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s =>
            {
                s.RemoveAll<ISecurityAlerts>();
                s.AddSingleton<ISecurityAlerts>(Alerts);
                if (LowSpikeThresholds) { s.RemoveAll<ISecuritySettings>(); s.AddScoped<ISecuritySettings, LowThresholds>(); }
            });
        }
    }

    [Fact]
    public async Task Admin_sign_in_and_role_changes_alert_admins_but_player_sign_in_does_not()
    {
        using var f = new AlertFactory();
        var player = await f.CreatePlayerAsync();
        Assert.DoesNotContain(f.Alerts.Raised, a => a.Kind == ISecurityAlerts.AdminSignIn);

        var admin = await f.CreateAdminAsync();
        var signIns = await f.Alerts.WaitForAsync(ISecurityAlerts.AdminSignIn);
        Assert.Contains(signIns, a => a.Key!.StartsWith(admin.Id.ToString(), StringComparison.Ordinal) && a.Detail.Contains(admin.Handle));

        var grant = await f.Send(HttpMethod.Post, $"/api/admin/users/{player.Id}/roles", admin.Token, new { role = "Referee" });
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
        var revoke = await f.Send(HttpMethod.Delete, $"/api/admin/users/{player.Id}/roles/Referee", admin.Token);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        var roleAlerts = await f.Alerts.WaitForAsync(ISecurityAlerts.RoleChange, 2);
        Assert.Contains(roleAlerts, a => a.Subject == "Role granted: Referee" && a.Detail.Contains(player.Handle));
        Assert.Contains(roleAlerts, a => a.Subject == "Role removed: Referee");

        // A refresh is not a new sign-in.
        var before = f.Alerts.Raised.Count(a => a.Kind == ISecurityAlerts.AdminSignIn);
        var loginClient = f.CreateHttpsClient();
        var login = await loginClient.PostAsJsonAsync("/api/auth/login", new { email = admin.Email, password = AuthHelpers.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await loginClient.RefreshAsync()).StatusCode);
        Assert.Equal(before + 1, f.Alerts.Raised.Count(a => a.Kind == ISecurityAlerts.AdminSignIn));
    }

    [Fact]
    public async Task A_bad_webhook_signature_alerts()
    {
        using var f = new AlertFactory();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/termii") { Content = new StringContent("{\"message_id\":\"x\"}", Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Termii-Signature", "not-a-signature");
        var response = await f.CreateHttpsClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var alert = Assert.Single(await f.Alerts.WaitForAsync(ISecurityAlerts.WebhookSignature));
        Assert.Equal("termii", alert.Key);
    }

    [Fact]
    public async Task Spikes_in_failed_logins_and_401s_alert_once_the_threshold_is_reached()
    {
        using var f = new AlertFactory { LowSpikeThresholds = true };
        var client = f.CreateHttpsClient();
        for (var i = 0; i < 2; i++)
            await client.PostAsJsonAsync("/api/auth/login", new { email = AuthHelpers.NewEmail(), password = "Wrong-password-123" });
        await Task.Delay(300);
        Assert.DoesNotContain(f.Alerts.Raised, a => a.Key == SecuritySpikeMonitor.FailedLogins);
        await client.PostAsJsonAsync("/api/auth/login", new { email = AuthHelpers.NewEmail(), password = "Wrong-password-123" });
        var failed = await f.Alerts.WaitForAsync(ISecurityAlerts.Spike);
        Assert.Contains(failed, a => a.Key == SecuritySpikeMonitor.FailedLogins && a.Subject == "Spike in failed sign-ins");
        // Failed sign-ins are their own count, not part of the 401 count.
        Assert.DoesNotContain(f.Alerts.Raised, a => a.Key == SecuritySpikeMonitor.Status401);

        for (var i = 0; i < 4; i++) await client.GetAsync("/api/auth/me");
        var spikes = await f.Alerts.WaitForAsync(ISecurityAlerts.Spike, 2);
        Assert.Contains(spikes, a => a.Key == SecuritySpikeMonitor.Status401 && a.Detail.Contains("threshold 4"));
    }

    [Fact]
    public void The_window_drops_old_events_and_memory_stays_bounded()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var monitor = new SecuritySpikeMonitor(clock);
        Assert.False(monitor.Record("401", 3, TimeSpan.FromMinutes(10), out _));
        Assert.False(monitor.Record("401", 3, TimeSpan.FromMinutes(10), out _));
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(monitor.Record("401", 3, TimeSpan.FromMinutes(10), out var afterWindow));
        Assert.Equal(1, afterWindow);
        for (var i = 0; i < 1000; i++) monitor.Record("401", 3, TimeSpan.FromMinutes(10), out _);
        Assert.True(monitor.Record("401", 3, TimeSpan.FromMinutes(10), out var bounded));
        Assert.True(bounded <= 6);
    }
}
