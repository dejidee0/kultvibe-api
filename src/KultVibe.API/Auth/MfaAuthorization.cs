using System.Security.Claims;
using KultVibe.Application.Identity;
using KultVibe.Infrastructure.Identity;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using QRCoder;

namespace KultVibe.API.Auth;

public static class MfaClaims
{
    public const string FailureReason = "MfaRequired";
    public const string RequiredMessage = "Confirm it's you with your authenticator app to continue.";

    /// <summary>When this access token's session last passed MFA (the "mfa_at" claim), or null.</summary>
    public static DateTime? MfaVerifiedAt(this ClaimsPrincipal user)
        => long.TryParse(user.FindFirst(AccessTokenIssuer.MfaClaim)?.Value, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;

    public static bool HasFreshMfa(this ClaimsPrincipal user, DateTime now)
        => user.MfaVerifiedAt() is DateTime at && now - at <= MfaService.Freshness && at <= now.AddMinutes(1);
}

/// <summary>Admin and referee endpoints: a JWT whose session passed MFA within the last 12 hours.</summary>
public sealed class MfaRequirement : IAuthorizationRequirement { }

public sealed class MfaRequirementHandler : AuthorizationHandler<MfaRequirement>
{
    private readonly TimeProvider _time;
    public MfaRequirementHandler(TimeProvider time) => _time = time;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MfaRequirement requirement)
    {
        if (context.User.HasFreshMfa(_time.GetUtcNow().UtcDateTime)) context.Succeed(requirement);
        else context.Fail(new AuthorizationFailureReason(this, MfaClaims.FailureReason));
        return Task.CompletedTask;
    }
}

/// <summary>
/// A 403 caused only by a missing or stale MFA check says so (errors: ["MfaRequired"]), so the web app can
/// show the authenticator step instead of "no access". Everything else keeps the default behaviour.
/// </summary>
public sealed class MfaAwareAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && authorizeResult.AuthorizationFailure?.FailureReasons.Any(r => r.Message == MfaClaims.FailureReason) == true)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiResponse.FailureResponse(MfaClaims.RequiredMessage, new List<string> { MfaClaims.FailureReason }));
            return;
        }
        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

/// <summary>QR codes for MFA enrolment (QRCoder, SVG output: no image libraries needed).</summary>
public sealed class SvgQrCodeRenderer : IQrCodeRenderer
{
    public string Svg(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(6, "#000000", "#FFFFFF", drawQuietZones: true);
    }
}
