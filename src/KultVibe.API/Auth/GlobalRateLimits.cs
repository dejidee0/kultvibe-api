using System.Security.Claims;
using System.Threading.RateLimiting;
using KultVibe.API.Realtime;
using Microsoft.AspNetCore.RateLimiting;

namespace KultVibe.API.Auth;

/// <summary>
/// Limits that apply to every request on top of each endpoint's own policy (Prompt 5, B4):
/// every write by a signed-in user counts against that user, wherever it comes from, and every
/// request counts against its IP. Both reply 429 with Retry-After.
/// </summary>
public static class GlobalRateLimits
{
    public sealed class Options
    {
        public const string SectionName = "Security:RateLimits";
        /// <summary>POST, PUT, PATCH and DELETE per signed-in user per 15 minutes.</summary>
        public int UserWritesPer15Minutes { get; set; } = 300;
        /// <summary>All requests per IP per minute.</summary>
        public int IpRequestsPerMinute { get; set; } = 600;
    }

    public static WebApplicationBuilder AddGlobalRateLimits(this WebApplicationBuilder builder)
    {
        var limits = builder.Configuration.GetSection(Options.SectionName).Get<Options>() ?? new Options();
        builder.Services.Configure<RateLimiterOptions>(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                {
                    var user = UserKey(context);
                    if (user is null || HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
                        || HttpMethods.IsOptions(context.Request.Method) || context.Request.Path.StartsWithSegments(KultVibeHub.Path))
                        return RateLimitPartition.GetNoLimiter("none");
                    return RateLimitPartition.GetFixedWindowLimiter("w:" + user, _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.UserWritesPer15Minutes, Window = TimeSpan.FromMinutes(15), QueueLimit = 0, AutoReplenishment = true,
                    });
                }),
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    RateLimitPartition.GetFixedWindowLimiter("ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"), _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.IpRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
                    })));
        });
        return builder;
    }

    /// <summary>The signed-in user's id, or null. Needs UseAuthentication before UseRateLimiter.</summary>
    public static string? UserKey(HttpContext context)
        => context.User.Identity?.IsAuthenticated == true ? context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub") : null;

    /// <summary>Per signed-in user when there is one, otherwise per IP.</summary>
    public static RateLimitPartition<string> PerUserOrIp(HttpContext context, int limit, TimeSpan window)
        => RateLimitPartition.GetFixedWindowLimiter(
            UserKey(context) is { } user ? "u:" + user : "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = window, QueueLimit = 0, AutoReplenishment = true });
}
