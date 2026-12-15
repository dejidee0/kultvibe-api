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
/// Email + password accounts (Phase 2). Every endpoint answers 404 until Features:AccountsOpen
/// is true. The refresh token only ever travels in the HttpOnly kv_refresh cookie.
/// </summary>
[ApiController]
[Route("api/auth")]
[RequiresAccountsOpen]
public class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly RefreshCookieOptions _cookie;

    public AuthController(IAuthService auth, IOptions<RefreshCookieOptions> cookie)
    {
        _auth = auth;
        _cookie = cookie.Value;
    }

    private string? Ip => HttpContext.Connection.RemoteIpAddress?.ToString();

    /// <summary>Create an account and email a 6-digit code. Same reply whether or not the email is already registered.</summary>
    [HttpPost("register")]
    [AllowAnonymous]
    [RequiresTurnstile]
    [EnableRateLimiting(RateLimitPolicies.AuthRegister)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request, CancellationToken ct)
    {
        var result = await _auth.RegisterAsync(request, Ip, ct);
        return StatusCode(StatusCodes.Status202Accepted, ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }

    /// <summary>Verify the email with the 6-digit code; signs the user in.</summary>
    [HttpPost("verify-otp")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<AuthResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> VerifyOtp([FromBody] VerifyOtpRequest request, CancellationToken ct)
        => SignedIn(await _auth.VerifyEmailAsync(request, Ip, ct), "Email verified");

    /// <summary>Send a new verification code (one per minute per email).</summary>
    [HttpPost("resend-otp")]
    [AllowAnonymous]
    [RequiresTurnstile]
    [EnableRateLimiting(RateLimitPolicies.AuthOtp)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ResendOtp([FromBody] ResendOtpRequest request, CancellationToken ct)
    {
        var result = await _auth.ResendVerificationAsync(request, Ip, ct);
        return StatusCode(StatusCodes.Status202Accepted, ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }

    /// <summary>Sign in. Wrong email and wrong password get the same 401.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [RequiresTurnstile]
    [EnableRateLimiting(RateLimitPolicies.AuthLogin)]
    [ProducesResponseType(typeof(ApiResponse<AuthResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
        => SignedIn(await _auth.LoginAsync(request, Ip, ct), "Signed in");

    /// <summary>Rotate the refresh cookie and return a new access token. Needs the X-KV-Client header.</summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthSession)]
    [ProducesResponseType(typeof(ApiResponse<AuthResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Refresh(CancellationToken ct)
    {
        try
        {
            return SignedIn(await _auth.RefreshAsync(RefreshCookie.Read(Request), Ip, ct), "Session refreshed");
        }
        catch (KultVibe.Domain.Exceptions.UnauthorizedException)
        {
            RefreshCookie.Clear(Response, _cookie);
            throw;
        }
    }

    /// <summary>End this session family and clear the cookie. Needs the X-KV-Client header.</summary>
    [HttpPost("logout")]
    [AllowAnonymous]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthSession)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await _auth.LogoutAsync(RefreshCookie.Read(Request), ct);
        RefreshCookie.Clear(Response, _cookie);
        return Ok(ApiResponse.SuccessResponse("Signed out"));
    }

    /// <summary>Sign out of every device: all refresh tokens and every access token issued so far stop working.</summary>
    [HttpPost("sessions/revoke-all")]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [RequiresClientHeader]
    [EnableRateLimiting(RateLimitPolicies.AuthSession)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SignOutEverywhere(CancellationToken ct)
    {
        await _auth.SignOutEverywhereAsync(User.GetUserId(), ct);
        RefreshCookie.Clear(Response, _cookie);
        return Ok(ApiResponse.SuccessResponse("Signed out on every device"));
    }

    /// <summary>Email a reset code. Same reply whether or not the email has an account.</summary>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [RequiresTurnstile]
    [EnableRateLimiting(RateLimitPolicies.AuthPassword)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request, CancellationToken ct)
    {
        var result = await _auth.ForgotPasswordAsync(request, Ip, ct);
        return StatusCode(StatusCodes.Status202Accepted, ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }

    /// <summary>Set a new password with the reset code. Signs out every session.</summary>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.AuthPassword)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request, CancellationToken ct)
    {
        var result = await _auth.ResetPasswordAsync(request, ct);
        RefreshCookie.Clear(Response, _cookie);
        return Ok(ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }

    /// <summary>The signed-in user.</summary>
    [HttpGet("me")]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [ProducesResponseType(typeof(ApiResponse<UserDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Me(CancellationToken ct)
        => Ok(ApiResponse<UserDto>.SuccessResponse(await _auth.GetMeAsync(User.GetUserId(), ct)));

    private IActionResult SignedIn(AuthSession session, string message)
    {
        RefreshCookie.Set(Response, session.RefreshToken, session.RefreshTokenExpiresAt, _cookie);
        return Ok(ApiResponse<AuthResponse>.SuccessResponse(session.Response, message));
    }
}

/// <summary>Profile fields set during onboarding and in settings.</summary>
[ApiController]
[Route("api/users")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class UsersController : ControllerBase
{
    private readonly IAuthService _auth;
    public UsersController(IAuthService auth) => _auth = auth;

    /// <summary>Update the signed-in user's profile. Only the fields sent change.</summary>
    [HttpPatch("me")]
    [ProducesResponseType(typeof(ApiResponse<UserDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateMe([FromBody] UpdateProfileRequest request, CancellationToken ct)
        => Ok(ApiResponse<UserDto>.SuccessResponse(await _auth.UpdateProfileAsync(User.GetUserId(), request, ct), "Profile saved"));

    /// <summary>Change password (needs the current one). Signs out every session, this one included.</summary>
    [HttpPost("me/password")]
    [EnableRateLimiting(RateLimitPolicies.AuthPassword)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, [FromServices] IOptions<RefreshCookieOptions> cookie, CancellationToken ct)
    {
        var result = await _auth.ChangePasswordAsync(User.GetUserId(), request, ct);
        RefreshCookie.Clear(Response, cookie.Value);
        return Ok(ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }
}

/// <summary>Google and Discord sign-in. Off until Features:OAuthGoogle / Features:OAuthDiscord and client IDs are set.</summary>
[ApiController]
[Route("api/auth/oauth")]
[RequiresAccountsOpen(AccountsMode.Open)]
[AllowAnonymous]
public class OAuthController : ControllerBase
{
    private readonly IOAuthService _oauth;
    private readonly RefreshCookieOptions _cookie;

    public OAuthController(IOAuthService oauth, IOptions<RefreshCookieOptions> cookie)
    {
        _oauth = oauth;
        _cookie = cookie.Value;
    }

    /// <summary>Which providers are switched on, so the frontend only shows working buttons.</summary>
    [HttpGet("providers")]
    [ProducesResponseType(typeof(ApiResponse<string[]>), StatusCodes.Status200OK)]
    public IActionResult Providers()
        => Ok(ApiResponse<string[]>.SuccessResponse(new[] { "google", "discord" }.Where(_oauth.IsEnabled).ToArray()));

    /// <summary>Redirect to the provider (state + PKCE).</summary>
    [HttpGet("{provider}/start")]
    [EnableRateLimiting(RateLimitPolicies.AuthLogin)]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Start(string provider, [FromQuery] string? returnTo, CancellationToken ct)
        => Redirect(await _oauth.StartAsync(provider, returnTo, ct));

    /// <summary>Provider callback. Redirects to /login with a one-time code, never a token.</summary>
    [HttpGet("{provider}/callback")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    public async Task<IActionResult> Callback(string provider, [FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken ct)
        => Redirect(await _oauth.CallbackAsync(provider, code, state, error, ct));

    /// <summary>Exchange the one-time code for a session (sets the refresh cookie).</summary>
    [HttpPost("exchange")]
    [EnableRateLimiting(RateLimitPolicies.AuthLogin)]
    [ProducesResponseType(typeof(ApiResponse<AuthResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Exchange([FromBody] OAuthExchangeRequest request, CancellationToken ct)
    {
        var session = await _oauth.ExchangeAsync(request, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        RefreshCookie.Set(Response, session.RefreshToken, session.RefreshTokenExpiresAt, _cookie);
        return Ok(ApiResponse<AuthResponse>.SuccessResponse(session.Response, "Signed in"));
    }
}

internal static class ClaimsPrincipalExtensions
{
    public static Guid GetUserId(this System.Security.Claims.ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst("sub")?.Value, out var id)
            ? id
            : throw new KultVibe.Domain.Exceptions.UnauthorizedException(AuthService.SessionExpiredMessage);
}
