using KultVibe.API.Auth;
using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Application.Identity;
using KultVibe.Application.Interfaces;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace KultVibe.API.Controllers;

[ApiController]
[Route("api/admin")]
// Admin role (JWT). The Phase 1 Basic credentials work only until the first admin exists.
[Authorize(Policy = IdentityModule.AdminPolicy)]
public class AdminController : ControllerBase
{
    private readonly IWaitlistService _waitlistService;
    private readonly IAuthService _auth;
    private readonly IMemoryCache _cache;

    public AdminController(IWaitlistService waitlistService, IAuthService auth, IMemoryCache cache)
    {
        _waitlistService = waitlistService;
        _auth = auth;
        _cache = cache;
    }

    /// <summary>
    /// One-time: give the Admin role to an existing, verified account. Works only while no admin
    /// exists (so only with the Phase 1 Basic credentials); afterwards Basic auth stops working.
    /// </summary>
    [HttpPost("bootstrap")]
    [ProducesResponseType(typeof(ApiResponse<UserDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BootstrapAdmin([FromBody] BootstrapAdminRequest request, CancellationToken ct)
    {
        var user = await _auth.BootstrapAdminAsync(request, ct);
        AdminAuthorizationHandler.ForgetCachedState(_cache);
        return Ok(ApiResponse<UserDto>.SuccessResponse(user, "Admin role granted. Sign in with that account from now on."));
    }

    /// <summary>All waitlist entries, paginated. CEO only.</summary>
    [HttpGet("waitlist")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<WaitlistAdminEntryDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWaitlist([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await _waitlistService.GetAdminListAsync(page, pageSize, ct);
        return Ok(ApiResponse<PagedResult<WaitlistAdminEntryDto>>.SuccessResponse(result));
    }

    /// <summary>Waitlist totals by user type, interest, game and legacy category. CEO only.</summary>
    [HttpGet("waitlist/summary")]
    [ProducesResponseType(typeof(ApiResponse<WaitlistSummaryResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWaitlistSummary(CancellationToken ct)
    {
        var result = await _waitlistService.GetSummaryAsync(ct);
        return Ok(ApiResponse<WaitlistSummaryResponse>.SuccessResponse(result));
    }

    /// <summary>Remove a waitlist entry. CEO only.</summary>
    [HttpDelete("waitlist/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteWaitlistEntry(Guid id, CancellationToken ct)
    {
        await _waitlistService.DeleteEntryAsync(id, ct);
        return Ok(ApiResponse.SuccessResponse("Waitlist entry removed"));
    }
}
