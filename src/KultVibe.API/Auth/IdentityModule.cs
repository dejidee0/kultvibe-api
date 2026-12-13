using System.Threading.RateLimiting;
using KultVibe.Application.Identity;
using KultVibe.Infrastructure.ExternalServices.Email;
using KultVibe.Infrastructure.Identity;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace KultVibe.API.Auth;

/// <summary>
/// Every endpoint names one of these, or is [AllowAnonymous] and listed in the reviewed allow-list
/// (tests/KultVibe.Api.Tests/Security/AnonymousEndpoints.cs). The auth coverage test enforces it.
/// </summary>
public static class AuthPolicies
{
    /// <summary>Any signed-in account (JWT bearer).</summary>
    public const string SignedIn = "SignedIn";
    /// <summary>Admin role with a recent MFA check.</summary>
    public const string Admin = IdentityModule.AdminPolicy;
    /// <summary>Referee (or Admin) role with a recent MFA check.</summary>
    public const string Referee = "Referee";
}

public static class IdentityModule
{
    public const string AdminPolicy = "Admin";

    /// <summary>JWT bearer auth, the Admin policy, auth rate limits and the dev email sink (TDD section 3).</summary>
    public static WebApplicationBuilder AddIdentityModule(this WebApplicationBuilder builder)
    {
        var services = builder.Services;

        services.Configure<AdminBasicAuthOptions>(AdminBasicAuthHandler.SchemeName, builder.Configuration.GetSection(AdminBasicAuthOptions.SectionName));
        services.Configure<RefreshCookieOptions>(builder.Configuration.GetSection(RefreshCookieOptions.SectionName));

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddScheme<AdminBasicAuthOptions, AdminBasicAuthHandler>(AdminBasicAuthHandler.SchemeName, _ => { });

        // Validation parameters come from the same key material that signs the tokens.
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<JwtKeyMaterial, IOptions<JwtOptions>, TimeProvider>((options, keys, jwt, time) =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Value.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Value.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = keys.SigningKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    // Same clock as the rest of the app (TimeProvider), so token lifetimes, MFA freshness and
                    // session cut-offs all agree.
                    LifetimeValidator = (notBefore, expires, _, p) =>
                    {
                        var now = time.GetUtcNow().UtcDateTime;
                        return (notBefore is null || notBefore.Value <= now + p.ClockSkew) && (expires is null || expires.Value > now - p.ClockSkew);
                    },
                    NameClaimType = "sub",
                    RoleClaimType = System.Security.Claims.ClaimTypes.Role,
                };
                options.Events = new JwtBearerEvents
                {
                    // "Sign out all devices", password changes and account deletion move the user's cut-off:
                    // access tokens issued before it stop working at once, not when they expire.
                    OnTokenValidated = async context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var userId)) { context.Fail("No subject"); return; }
                        var cutoff = await context.HttpContext.RequestServices.GetRequiredService<ISessionCutoff>().GetAsync(userId, context.HttpContext.RequestAborted);
                        if (cutoff is null) return;
                        var issuedAt = long.TryParse(context.Principal!.FindFirst("iat")?.Value, out var iat) ? DateTimeOffset.FromUnixTimeSeconds(iat).UtcDateTime : DateTime.MinValue;
                        if (issuedAt < cutoff.Value.AddTicks(-(cutoff.Value.Ticks % TimeSpan.TicksPerSecond))) context.Fail("Session was signed out");
                    },
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(ApiResponse.FailureResponse("Sign in to continue"));
                    },
                    OnForbidden = async context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(ApiResponse.FailureResponse("You do not have access to this"));
                    },
                };
            });

        services.AddMemoryCache();
        services.AddScoped<IAuthorizationHandler, AdminAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, MfaRequirementHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, MfaAwareAuthorizationResultHandler>();
        services.AddSingleton<IQrCodeRenderer, SvgQrCodeRenderer>();
        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthPolicies.SignedIn, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser());
            options.AddPolicy(AuthPolicies.Referee, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireRole("Referee", "Admin")
                .AddRequirements(new MfaRequirement()));
            // Admin = a signed-in user with the Admin role. Until the first such user exists,
            // the Phase 1 Basic credentials still work so the owner can bootstrap one.
            options.AddPolicy(AdminPolicy, policy => policy
                // Basic first: it only sets headers, then the bearer handler writes the JSON body.
                .AddAuthenticationSchemes(AdminBasicAuthHandler.SchemeName, JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .AddRequirements(new AdminRequirement()));
        });

        services.Configure<RateLimiterOptions>(options =>
        {
            AddIpPolicy(options, RateLimitPolicies.AuthRegister, 5, TimeSpan.FromHours(1));
            AddIpPolicy(options, RateLimitPolicies.AuthOtp, 20, TimeSpan.FromMinutes(15));
            AddIpPolicy(options, RateLimitPolicies.AuthLogin, 20, TimeSpan.FromMinutes(15));
            AddIpPolicy(options, RateLimitPolicies.AuthPassword, 10, TimeSpan.FromMinutes(15));
            AddIpPolicy(options, RateLimitPolicies.AuthSession, 120, TimeSpan.FromMinutes(15));
        });

        // Development only: print OTP codes to the log instead of emailing them.
        if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Email:DevelopmentLogSender"))
        {
            services.AddSingleton<IAuthEmailSender, DevelopmentLogAuthEmailSender>();
        }

        return builder;
    }

    private static void AddIpPolicy(RateLimiterOptions options, string name, int limit, TimeSpan window)
        => options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = window, QueueLimit = 0, AutoReplenishment = true }));

    /// <summary>Fails fast when accounts are open but the signing secret is missing.</summary>
    public static void ValidateIdentityConfiguration(this WebApplication app) => _ = app.Services.GetRequiredService<JwtKeyMaterial>();
}

public sealed class AdminRequirement : IAuthorizationRequirement { }

public sealed class AdminAuthorizationHandler : AuthorizationHandler<AdminRequirement>
{
    private const string CacheKey = "identity:any-admin";
    private readonly IIdentityRepository _repo;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;

    public AdminAuthorizationHandler(IIdentityRepository repo, IMemoryCache cache, TimeProvider time)
    {
        _repo = repo; _cache = cache; _time = time;
    }

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRequirement requirement)
    {
        var viaBearer = context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType != AdminBasicAuthHandler.SchemeName
                                                          && i.HasClaim(System.Security.Claims.ClaimTypes.Role, "Admin"));
        if (viaBearer)
        {
            // Prompt 5: an admin session must have passed TOTP MFA within the last 12 hours.
            if (context.User.HasFreshMfa(_time.GetUtcNow().UtcDateTime)) context.Succeed(requirement);
            else context.Fail(new AuthorizationFailureReason(this, MfaClaims.FailureReason));
            return;
        }

        var viaBasic = context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType == AdminBasicAuthHandler.SchemeName);
        if (viaBasic && !await AnyAdminAsync()) context.Succeed(requirement);
    }

    private async Task<bool> AnyAdminAsync()
    {
        // Once true it stays true; only "no admin yet" is re-checked.
        if (_cache.TryGetValue(CacheKey, out bool cached) && cached) return true;
        var any = await _repo.AnyAdminAsync();
        if (any) _cache.Set(CacheKey, true);
        return any;
    }

    public static void ForgetCachedState(IMemoryCache cache) => cache.Remove(CacheKey);
}

/// <summary>
/// Returns 404 for every account endpoint while accounts are Closed. In Preview the endpoints run and
/// AuthService answers anyone outside the allow-list with the same 404 (see <see cref="IAccountsAccess"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresAccountsOpenAttribute : Attribute, IAsyncActionFilter
{
    /// <summary>The lowest mode that lets the request through (OAuth needs Open: it has no allow-list check).</summary>
    public AccountsMode Minimum { get; }

    public RequiresAccountsOpenAttribute(AccountsMode minimum = AccountsMode.Preview) => Minimum = minimum;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var access = context.HttpContext.RequestServices.GetRequiredService<IAccountsAccess>();
        if (await access.GetModeAsync(context.HttpContext.RequestAborted) < Minimum)
        {
            context.Result = new NotFoundObjectResult(ApiResponse.FailureResponse(IAccountsAccess.NotOpenMessage));
            return;
        }
        await next();
    }
}

/// <summary>
/// CSRF defence for cookie-authenticated endpoints (refresh, logout, MFA, sign out everywhere):
/// 1. the X-KV-Client anti-forgery header: a cross-site form or image cannot set it, and a cross-site
///    fetch that sets it must pass the CORS preflight;
/// 2. an Origin check: when the browser sends Origin (it always does on POST), it must be one of
///    CORS:AllowedOrigins or this API's own origin. Non-browser clients send no Origin and cannot be CSRF'd.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresClientHeaderAttribute : Attribute, IActionFilter
{
    public const string HeaderName = "X-KV-Client";
    public const string BadOriginMessage = "This request came from a site we don't trust.";

    public void OnActionExecuting(ActionExecutingContext context)
    {
        var request = context.HttpContext.Request;
        if (!request.Headers.ContainsKey(HeaderName))
        {
            context.Result = new BadRequestObjectResult(ApiResponse.FailureResponse($"Missing {HeaderName} header"));
            return;
        }
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return;
        var configured = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>()["CORS:AllowedOrigins"] ?? string.Empty;
        var allowed = configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append($"{request.Scheme}://{request.Host}");
        if (!allowed.Contains(origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
            context.Result = new ObjectResult(ApiResponse.FailureResponse(BadOriginMessage)) { StatusCode = StatusCodes.Status403Forbidden };
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}

/// <summary>Refresh cookie settings. Bound from "Auth:RefreshCookie".</summary>
public sealed class RefreshCookieOptions
{
    public const string SectionName = "Auth:RefreshCookie";
    /// <summary>
    /// __Host- prefix (Prompt 5, C3): the browser only accepts it with Secure, Path=/ and no Domain, so no
    /// other subdomain can set or shadow it.
    /// </summary>
    public const string CookieName = "__Host-kv_refresh";
    /// <summary>The pre-Prompt 5 cookie (Path=/api/auth). Still read so nobody is signed out by the switch; cleared on use.</summary>
    public const string LegacyCookieName = "kv_refresh";

    /// <summary>
    /// Strict works because www.kultvibe.com and api.kultvibe.com are the same site. None would only be
    /// needed for a cross-site front end (it then relies on the Origin and header checks alone).
    /// </summary>
    public string SameSite { get; set; } = "Strict";
}

public static class RefreshCookie
{
    public static void Set(HttpResponse response, string token, DateTime expiresAt, RefreshCookieOptions options)
    {
        response.Cookies.Append(RefreshCookieOptions.CookieName, token, Build(expiresAt, options));
        ClearLegacy(response);
    }

    public static void Clear(HttpResponse response, RefreshCookieOptions options)
    {
        response.Cookies.Delete(RefreshCookieOptions.CookieName, Build(DateTime.UnixEpoch, options));
        ClearLegacy(response);
    }

    public static string? Read(HttpRequest request)
        => request.Cookies[RefreshCookieOptions.CookieName] is { Length: > 0 } current ? current : request.Cookies[RefreshCookieOptions.LegacyCookieName];

    private static void ClearLegacy(HttpResponse response)
    {
        if (response.HttpContext.Request.Cookies.ContainsKey(RefreshCookieOptions.LegacyCookieName))
            response.Cookies.Delete(RefreshCookieOptions.LegacyCookieName, new CookieOptions { HttpOnly = true, Secure = true, Path = "/api/auth", SameSite = SameSiteMode.Lax });
    }

    private static CookieOptions Build(DateTime expiresAt, RefreshCookieOptions options) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = Enum.TryParse<SameSiteMode>(options.SameSite, true, out var mode) ? mode : SameSiteMode.Strict,
        Path = "/",
        Expires = expiresAt,
        IsEssential = true,
    };
}
