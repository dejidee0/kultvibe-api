using KultVibe.API.Auth;
using KultVibe.Application.Identity;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace KultVibe.API.Controllers;

/// <summary>
/// TOTP MFA for admins and referees (Prompt 5). Enrol with a QR code, confirm with the first code (ten
/// recovery codes are returned once), then verify once per 12 hours to use admin or referee screens.
/// Confirm and verify rotate the HttpOnly refresh cookie, so they need the anti-forgery header.
/// </summary>
[ApiController]
[Route("api/auth/mfa")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class MfaController : ControllerBase
{
    private readonly IMfaService _mfa;
    private readonly RefreshCookieOptions _cookie;
    private readonly TimeProvider _time;

    public MfaController(IMfaService mfa, IOptions<RefreshCookieOptions> cookie, TimeProvider time)
    {
        _mfa = mfa; _cookie = cookie.Value; _time = time;
    }

    private Guid Me => User.GetUserId();
    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<MfaStatusDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken ct)
        => Ok(ApiResponse<MfaStatusDto>.SuccessResponse(await _mfa.StatusAsync(Me, User.MfaVerifiedAt(), ct)));

    /// <summary>Start (or restart) set-up: a new secret as a QR code. Valid for 30 minutes.</summary>
    [HttpPost("enroll")]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<MfaEnrolmentDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Enroll(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(ApiResponse<MfaEnrolmentDto>.SuccessResponse(await _mfa.BeginEnrolmentAsync(Me, ct)));
    }

    /// <summary>Finish set-up with the first code. Returns the ten recovery codes once.</summary>
    [HttpPost("enroll/confirm")]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<MfaSessionResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Confirm([FromBody] MfaCodeRequest request, CancellationToken ct)
        => Signed(await _mfa.ConfirmEnrolmentAsync(Me, request, RefreshCookie.Read(Request), Ip, ct), "MFA is on");

    /// <summary>Prove it's you (authenticator code or one recovery code) for the next 12 hours.</summary>
    [HttpPost("verify")]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<MfaSessionResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Verify([FromBody] MfaCodeRequest request, CancellationToken ct)
        => Signed(await _mfa.VerifyAsync(Me, request, RefreshCookie.Read(Request), Ip, ct), "Verified");

    /// <summary>Replace the recovery codes (needs a current code). The old ones stop working.</summary>
    [HttpPost("recovery-codes")]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<MfaSessionResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RecoveryCodes([FromBody] MfaCodeRequest request, CancellationToken ct)
        => Signed(await _mfa.RegenerateRecoveryCodesAsync(Me, request, RefreshCookie.Read(Request), Ip, ct), "New recovery codes");

    private IActionResult Signed(MfaSession result, string message)
    {
        Response.Headers.CacheControl = "no-store";
        RefreshCookie.Set(Response, result.Session.RefreshToken, result.Session.RefreshTokenExpiresAt, _cookie);
        return Ok(ApiResponse<MfaSessionResponse>.SuccessResponse(new MfaSessionResponse { Session = result.Session.Response, RecoveryCodes = result.RecoveryCodes }, message));
    }
}
