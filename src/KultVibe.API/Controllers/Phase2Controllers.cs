using KultVibe.API.Auth;
using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Infrastructure.ExternalServices.Sms;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KultVibe.API.Controllers;

internal static class ControllerHelpers
{
    /// <summary>The signed-in user, or null for anonymous callers (public endpoints).</summary>
    public static Guid? OptionalUserId(this System.Security.Claims.ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst("sub")?.Value, out var id) ? id : null;

    /// <summary>Admin caller for the audit log. Null user id when the Phase 1 Basic credentials were used.</summary>
    public static AdminActor Actor(this ControllerBase c)
        => new(c.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType != AdminBasicAuthHandler.SchemeName) ? c.User.OptionalUserId() : null,
               c.HttpContext.Connection.RemoteIpAddress?.ToString());
}

/// <summary>The signed-in user's own data (Phase 2). 404 while accounts are closed.</summary>
[ApiController]
[Route("api/users/me")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class MeController : ControllerBase
{
    private Guid Me => User.GetUserId();

    /// <summary>Ratings per game, overall rank, recent ELO history, streak and the tier ladder.</summary>
    [HttpGet("ranks")]
    [ProducesResponseType(typeof(ApiResponse<MyRanksDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Ranks([FromServices] IRankService ranks, CancellationToken ct)
        => Ok(ApiResponse<MyRanksDto>.SuccessResponse(await ranks.ForUserAsync(Me, ct)));

    [HttpGet("streak")]
    [ProducesResponseType(typeof(ApiResponse<StreakDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Streak([FromServices] IRankService ranks, CancellationToken ct)
        => Ok(ApiResponse<StreakDto>.SuccessResponse(await ranks.StreakAsync(Me, ct)));

    [HttpGet("matches")]
    [ProducesResponseType(typeof(ApiResponse<MatchSummaryDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Matches([FromServices] IMatchService matches, CancellationToken ct)
        => Ok(ApiResponse<MatchSummaryDto[]>.SuccessResponse(await matches.ForUserAsync(Me, 20, ct)));

    [HttpGet("tournaments")]
    [ProducesResponseType(typeof(ApiResponse<MyTournamentDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Tournaments([FromServices] ITournamentService tournaments, CancellationToken ct)
        => Ok(ApiResponse<MyTournamentDto[]>.SuccessResponse(await tournaments.ForUserAsync(Me, ct)));

    [HttpGet("achievements")]
    [ProducesResponseType(typeof(ApiResponse<AchievementDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Achievements([FromServices] IAchievementService achievements, CancellationToken ct)
        => Ok(ApiResponse<AchievementDto[]>.SuccessResponse(await achievements.ForUserAsync(Me, ct)));

    [HttpGet("referrals")]
    [ProducesResponseType(typeof(ApiResponse<ReferralSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Referrals([FromServices] IReferralService referrals, CancellationToken ct)
        => Ok(ApiResponse<ReferralSummaryDto>.SuccessResponse(await referrals.GetMineAsync(Me, ct)));

    [HttpGet("teams")]
    [ProducesResponseType(typeof(ApiResponse<TeamSummaryDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Teams([FromServices] ITeamService teams, CancellationToken ct)
        => Ok(ApiResponse<TeamSummaryDto[]>.SuccessResponse(await teams.ForUserAsync(Me, ct)));

    [HttpGet("team-invites")]
    [ProducesResponseType(typeof(ApiResponse<TeamInviteDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> TeamInvites([FromServices] ITeamService teams, CancellationToken ct)
        => Ok(ApiResponse<TeamInviteDto[]>.SuccessResponse(await teams.MyInvitesAsync(Me, ct)));

    /// <summary>Signed parameters for uploading an avatar straight to Cloudinary (JPG, PNG or WebP, size-limited).</summary>
    [HttpPost("avatar/signature")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<AvatarUploadSignatureDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AvatarSignature([FromServices] IAvatarService avatars, CancellationToken ct)
        => Ok(ApiResponse<AvatarUploadSignatureDto>.SuccessResponse(await avatars.CreateSignatureAsync(Me, ct)));

    /// <summary>Confirm an uploaded avatar; the server checks format and size with Cloudinary before saving it.</summary>
    [HttpPut("avatar")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<string>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmAvatar([FromBody] ConfirmAvatarRequest request, [FromServices] IAvatarService avatars, CancellationToken ct)
        => Ok(ApiResponse<string>.SuccessResponse(await avatars.ConfirmAsync(Me, request, ct), "Avatar saved"));

    [HttpDelete("avatar")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RemoveAvatar([FromServices] IAvatarService avatars, CancellationToken ct)
    {
        await avatars.RemoveAsync(Me, ct);
        return Ok(ApiResponse.SuccessResponse("Avatar removed"));
    }

    /// <summary>Send a 6-digit code by SMS. 404 while Features:PhoneVerification is off.</summary>
    [HttpPost("phone")]
    [RequiresTurnstile]
    [EnableRateLimiting(RateLimitPolicies.PhoneOtp)]
    [ProducesResponseType(typeof(ApiResponse<GenericAuthMessage>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> StartPhone([FromBody] StartPhoneVerificationRequest request, [FromServices] IPhoneVerificationService phone, CancellationToken ct)
    {
        var result = await phone.StartAsync(Me, request, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        return StatusCode(StatusCodes.Status202Accepted, ApiResponse<GenericAuthMessage>.SuccessResponse(result, result.Message));
    }

    [HttpPost("phone/verify")]
    [EnableRateLimiting(RateLimitPolicies.PhoneOtp)]
    [ProducesResponseType(typeof(ApiResponse<UserDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VerifyPhone([FromBody] ConfirmPhoneRequest request, [FromServices] IPhoneVerificationService phone, CancellationToken ct)
        => Ok(ApiResponse<UserDto>.SuccessResponse(await phone.ConfirmAsync(Me, request, ct), "Phone verified"));

    /// <summary>Everything we hold about you, as JSON.</summary>
    [HttpGet("export")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Export([FromServices] IAccountDataService data, CancellationToken ct)
    {
        var export = await data.ExportAsync(Me, ct);
        Response.Headers.ContentDisposition = "attachment; filename=\"kultvibe-data.json\"";
        return Ok(ApiResponse<object>.SuccessResponse(export));
    }

    /// <summary>Delete the account: personal fields are erased, results and audit references stay.</summary>
    [HttpDelete]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> DeleteAccount([FromServices] IAccountDataService data, [FromServices] Microsoft.Extensions.Options.IOptions<RefreshCookieOptions> cookie, CancellationToken ct)
    {
        await data.DeleteAsync(Me, ct);
        RefreshCookie.Clear(Response, cookie.Value);
        return Ok(ApiResponse.SuccessResponse("Account deleted"));
    }
}

/// <summary>In-app notifications. Pushes arrive on /hubs/kultvibe as NotificationReceived.</summary>
[ApiController]
[Route("api/notifications")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class NotificationsController : ControllerBase
{
    private readonly INotificationService _notifications;
    public NotificationsController(INotificationService notifications) => _notifications = notifications;
    private Guid Me => User.GetUserId();

    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<NotificationDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] bool unreadOnly = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => Ok(ApiResponse<PagedResult<NotificationDto>>.SuccessResponse(await _notifications.ListAsync(Me, unreadOnly, new PageQuery { Page = page, PageSize = pageSize }, ct)));

    [HttpGet("unread-count")]
    [ProducesResponseType(typeof(ApiResponse<UnreadCountDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UnreadCount(CancellationToken ct)
        => Ok(ApiResponse<UnreadCountDto>.SuccessResponse(new UnreadCountDto { Unread = await _notifications.UnreadCountAsync(Me, ct) }));

    [HttpPost("{id:guid}/read")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Read(Guid id, CancellationToken ct)
    {
        await _notifications.MarkReadAsync(Me, id, ct);
        return Ok(ApiResponse.SuccessResponse("Marked as read"));
    }

    [HttpPost("read-all")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ReadAll(CancellationToken ct)
    {
        await _notifications.MarkAllReadAsync(Me, ct);
        return Ok(ApiResponse.SuccessResponse("All marked as read"));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await _notifications.DeleteAsync(Me, id, ct);
        return Ok(ApiResponse.SuccessResponse("Notification removed"));
    }

    [HttpDelete]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Clear(CancellationToken ct)
    {
        await _notifications.ClearAsync(Me, ct);
        return Ok(ApiResponse.SuccessResponse("Notifications cleared"));
    }
}

[ApiController]
[Route("api/teams")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class TeamsController : ControllerBase
{
    private readonly ITeamService _teams;
    public TeamsController(ITeamService teams) => _teams = teams;
    private Guid Me => User.GetUserId();

    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<TeamDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateTeamRequest request, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<TeamDto>.SuccessResponse(await _teams.CreateAsync(Me, request, ct), "Team created"));

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<TeamDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        => Ok(ApiResponse<TeamDto>.SuccessResponse(await _teams.GetAsync(id, User.OptionalUserId(), ct)));

    /// <summary>Captain only: invite a player by handle.</summary>
    [HttpPost("{id:guid}/invites")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<TeamInviteDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Invite(Guid id, [FromBody] InviteToTeamRequest request, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<TeamInviteDto>.SuccessResponse(await _teams.InviteAsync(Me, id, request, ct), "Invite sent"));

    [HttpPost("{id:guid}/leave")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Leave(Guid id, CancellationToken ct)
    {
        await _teams.LeaveAsync(Me, id, ct);
        return Ok(ApiResponse.SuccessResponse("You left the team"));
    }

    [HttpPost("~/api/team-invites/{inviteId:guid}/accept")]
    [ProducesResponseType(typeof(ApiResponse<TeamDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Accept(Guid inviteId, CancellationToken ct)
        => Ok(ApiResponse<TeamDto>.SuccessResponse(await _teams.RespondAsync(Me, inviteId, true, ct), "Welcome to the team"));

    [HttpPost("~/api/team-invites/{inviteId:guid}/decline")]
    [ProducesResponseType(typeof(ApiResponse<TeamDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Decline(Guid inviteId, CancellationToken ct)
        => Ok(ApiResponse<TeamDto>.SuccessResponse(await _teams.RespondAsync(Me, inviteId, false, ct), "Invite declined"));
}

/// <summary>Tournaments: browsing is public; registering needs an account.</summary>
[ApiController]
[Route("api/tournaments")]
public class TournamentsController : ControllerBase
{
    private readonly ITournamentService _tournaments;
    public TournamentsController(ITournamentService tournaments) => _tournaments = tournaments;

    [AllowAnonymous]
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<TournamentListItemDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] TournamentFilter filter, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<TournamentListItemDto>>.SuccessResponse(await _tournaments.ListAsync(filter, ct)));

    /// <summary>The featured tournament (homepage banner) while it is open or in progress; data is null otherwise.</summary>
    [AllowAnonymous]
    [HttpGet("featured")]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any)]
    [ProducesResponseType(typeof(ApiResponse<TournamentListItemDto?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Featured(CancellationToken ct)
        => Ok(ApiResponse<TournamentListItemDto?>.SuccessResponse(await _tournaments.FeaturedAsync(ct)));

    [AllowAnonymous]
    [HttpGet("{id:guid}")]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await _tournaments.GetAsync(id, User.OptionalUserId(), ct)));

    /// <summary>Free registration. Closes at the deadline or when full.</summary>
    [HttpPost("{id:guid}/registration")]
    [RequiresAccountsOpen]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Register(Guid id, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await _tournaments.RegisterAsync(id, User.GetUserId(), ct), "You're registered"));

    [HttpDelete("{id:guid}/registration")]
    [RequiresAccountsOpen]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Withdraw(Guid id, CancellationToken ct)
    {
        await _tournaments.WithdrawAsync(id, User.GetUserId(), ct);
        return Ok(ApiResponse.SuccessResponse("Registration withdrawn"));
    }
}

[ApiController]
[Route("api/leaderboards")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.PublicRead)]
public class LeaderboardsController : ControllerBase
{
    /// <summary>scope = global | region | city; period = weekly | monthly | all; optional game.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<LeaderboardRowDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get([FromQuery] LeaderboardQuery query, [FromServices] ILeaderboardService boards, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<LeaderboardRowDto>>.SuccessResponse(await boards.GetAsync(query, ct)));

    /// <summary>City rivalry: ELO gained this week (Monday, Lagos time) by each city's players.</summary>
    [HttpGet("cities")]
    [ProducesResponseType(typeof(ApiResponse<CityRivalryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Cities([FromServices] ILeaderboardService boards, CancellationToken ct)
        => Ok(ApiResponse<CityRivalryDto>.SuccessResponse(await boards.CityRivalryAsync(ct)));

    [HttpGet("recruiters")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<RecruiterDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Recruiters([FromServices] IReferralService referrals, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => Ok(ApiResponse<PagedResult<RecruiterDto>>.SuccessResponse(await referrals.TopRecruitersAsync(new PageQuery { Page = page, PageSize = pageSize }, ct)));

    [HttpGet("tiers")]
    [ProducesResponseType(typeof(ApiResponse<RankTierDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Tiers([FromServices] IRankService ranks, CancellationToken ct)
        => Ok(ApiResponse<RankTierDto[]>.SuccessResponse(await ranks.TiersAsync(ct)));
}

[ApiController]
[Route("api/players")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.PublicRead)]
public class PlayersController : ControllerBase
{
    /// <summary>Public profile by handle: ranks, streak, achievements, recent results, teams. No private fields.</summary>
    [HttpGet("{handle}")]
    [ProducesResponseType(typeof(ApiResponse<PublicProfileDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(string handle, [FromServices] IProfileService profiles, CancellationToken ct)
        => Ok(ApiResponse<PublicProfileDto>.SuccessResponse(await profiles.GetPublicAsync(handle, ct)));
}

[ApiController]
[Route("api/search")]
[AllowAnonymous]
public class SearchController : ControllerBase
{
    /// <summary>Players, creators and tournaments. type = all | players | creators | tournaments.</summary>
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.Search)]
    [ProducesResponseType(typeof(ApiResponse<SearchResultDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Search([FromQuery] string q, [FromServices] ISearchService search, [FromQuery] string? type = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 10, CancellationToken ct = default)
        => Ok(ApiResponse<SearchResultDto>.SuccessResponse(await search.SearchAsync(q, type, new PageQuery { Page = page, PageSize = pageSize }, ct)));
}

/// <summary>Termii delivery reports. Signed with X-Termii-Signature (HMAC-SHA512 of the body).</summary>
[ApiController]
[Route("api/webhooks")]
[AllowAnonymous]
public class WebhooksController : ControllerBase
{
    [HttpPost("termii")]
    [EnableRateLimiting(RateLimitPolicies.Webhook)]
    [RequestSizeLimit(64 * 1024)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Termii([FromServices] ITermiiWebhookHandler handler, [FromServices] ISecurityAlerts alerts, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var outcome = await handler.HandleAsync(buffer.ToArray(), Request.Headers["X-Termii-Signature"].FirstOrDefault(), ct);
        if (outcome == WebhookOutcome.Unauthorized)
            await alerts.RaiseAsync(ISecurityAlerts.WebhookSignature, "Webhook signature failure (Termii)",
                $"A Termii delivery webhook with a missing or wrong signature was rejected at {DateTime.UtcNow:u} from {HttpContext.Connection.RemoteIpAddress}. Check Termii:WebhookSecret if this repeats.",
                "termii", ct);
        return outcome switch
        {
            WebhookOutcome.Unauthorized => StatusCode(StatusCodes.Status401Unauthorized, ApiResponse.FailureResponse("Invalid signature")),
            WebhookOutcome.Duplicate => Ok(ApiResponse.SuccessResponse("Already recorded")),
            _ => Ok(ApiResponse.SuccessResponse("Recorded")),
        };
    }
}

/// <summary>Admin screens (Phase 2): tournaments, results, users and roles, sources, Founding settings, audit, AI budgets.</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = IdentityModule.AdminPolicy)]
public class AdminPhase2Controller : ControllerBase
{
    [HttpPost("tournaments")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateTournament([FromBody] SaveTournamentRequest request, [FromServices] ITournamentService tournaments, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.CreateAsync(request, this.Actor(), ct), "Tournament created"));

    [HttpPut("tournaments/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateTournament(Guid id, [FromBody] SaveTournamentRequest request, [FromServices] ITournamentService tournaments, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.UpdateAsync(id, request, this.Actor(), ct), "Tournament saved"));

    /// <summary>Admin view of one tournament (includes the group link).</summary>
    [HttpGet("tournaments/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTournament(Guid id, [FromServices] ITournamentService tournaments, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.GetForAdminAsync(id, ct)));

    /// <summary>"Mark winner": sets 1st (required), 2nd and 3rd, completes the tournament and awards placement achievements.</summary>
    [HttpPost("tournaments/{id:guid}/places")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> MarkPlaces(Guid id, [FromBody] MarkPlacesRequest request, [FromServices] ITournamentService tournaments, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.MarkPlacesAsync(id, request, this.Actor(), ct), "Places saved"));

    /// <summary>Registered players as CSV (handle, email, verified phone, city, registration time). Admin only.</summary>
    [HttpGet("tournaments/{id:guid}/registrations.csv")]
    [Produces("text/csv")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportRegistrations(Guid id, [FromServices] ITournamentService tournaments, CancellationToken ct)
    {
        var csv = await tournaments.ExportRegistrationsCsvAsync(id, this.Actor(), ct);
        Response.Headers.CacheControl = "no-store";
        // UTF-8 with BOM so Excel shows ₦ and accented names correctly.
        return File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv; charset=utf-8", $"registrations-{id:N}.csv");
    }

    [HttpPost("tournaments/{id:guid}/sponsor-logo/signature")]
    [ProducesResponseType(typeof(ApiResponse<AvatarUploadSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SponsorLogoSignature(Guid id, [FromServices] ISponsorLogoService logos, CancellationToken ct)
        => Ok(ApiResponse<AvatarUploadSignatureDto>.SuccessResponse(await logos.CreateSignatureAsync(id, ct)));

    [HttpPut("tournaments/{id:guid}/sponsor-logo")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ConfirmSponsorLogo(Guid id, [FromBody] SponsorLogoConfirmRequest request, [FromServices] ISponsorLogoService logos, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await logos.ConfirmAsync(id, request, this.Actor(), ct), "Logo saved"));

    [HttpDelete("tournaments/{id:guid}/sponsor-logo")]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RemoveSponsorLogo(Guid id, [FromServices] ISponsorLogoService logos, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await logos.RemoveAsync(id, this.Actor(), ct), "Logo removed"));

    /// <summary>Record a result: both ratings, history and the audit row in one transaction; raises MatchConfirmed.</summary>
    [HttpPost("matches")]
    [ProducesResponseType(typeof(ApiResponse<MatchSummaryDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RecordMatch([FromBody] RecordMatchRequest request, [FromServices] IMatchService matches, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<MatchSummaryDto>.SuccessResponse(await matches.RecordAsync(request, this.Actor(), ct), "Result recorded"));

    /// <summary>Corrections are reversing entries, never edits.</summary>
    [HttpPost("matches/{id:guid}/reverse")]
    [ProducesResponseType(typeof(ApiResponse<MatchSummaryDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReverseMatch(Guid id, [FromBody] ReverseMatchRequest request, [FromServices] IMatchService matches, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<MatchSummaryDto>.SuccessResponse(await matches.ReverseAsync(id, request, this.Actor(), ct), "Result reversed"));

    [HttpGet("matches")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<MatchSummaryDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Matches([FromServices] IMatchService matches, [FromQuery] Guid? tournamentId = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => Ok(ApiResponse<PagedResult<MatchSummaryDto>>.SuccessResponse(await matches.ListAsync(tournamentId, new PageQuery { Page = page, PageSize = pageSize }, ct)));

    [HttpGet("users")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<AdminUserDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Users([FromServices] IAdminService admin, [FromQuery] string? q = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
        => Ok(ApiResponse<PagedResult<AdminUserDto>>.SuccessResponse(await admin.UsersAsync(q, new PageQuery { Page = page, PageSize = pageSize }, ct)));

    [HttpPost("users/{id:guid}/roles")]
    [ProducesResponseType(typeof(ApiResponse<AdminUserDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GrantRole(Guid id, [FromBody] RoleRequest request, [FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<AdminUserDto>.SuccessResponse(await admin.GrantRoleAsync(id, request, this.Actor(), ct), "Role granted"));

    [HttpDelete("users/{id:guid}/roles/{role}")]
    [ProducesResponseType(typeof(ApiResponse<AdminUserDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RevokeRole(Guid id, string role, [FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<AdminUserDto>.SuccessResponse(await admin.RevokeRoleAsync(id, role, this.Actor(), ct), "Role removed"));

    /// <summary>Waitlist signups and accounts by acquisition source (?ref=).</summary>
    [HttpGet("signups/sources")]
    [ProducesResponseType(typeof(ApiResponse<SourceBreakdownRowDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Sources([FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<SourceBreakdownRowDto[]>.SuccessResponse(await admin.SourcesAsync(ct)));

    [HttpGet("settings/founding-members")]
    [ProducesResponseType(typeof(ApiResponse<FoundingSettingsDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> FoundingSettings([FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<FoundingSettingsDto>.SuccessResponse(await admin.FoundingSettingsAsync(ct)));

    [HttpPut("settings/founding-members")]
    [ProducesResponseType(typeof(ApiResponse<FoundingSettingsDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SaveFoundingSettings([FromBody] UpdateFoundingSettingsRequest request, [FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<FoundingSettingsDto>.SuccessResponse(await admin.UpdateFoundingSettingsAsync(request, this.Actor(), ct), "Saved"));

    /// <summary>Accounts mode (Closed, Preview, Open) and the Preview allow-list. Takes effect within 30 seconds, no redeploy.</summary>
    [HttpGet("settings/accounts")]
    [ProducesResponseType(typeof(ApiResponse<AccountsSettingsDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> AccountsSettings([FromServices] IAccountsAccess access, CancellationToken ct)
        => Ok(ApiResponse<AccountsSettingsDto>.SuccessResponse(await access.GetSettingsAsync(ct)));

    [HttpPut("settings/accounts")]
    [ProducesResponseType(typeof(ApiResponse<AccountsSettingsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveAccountsSettings([FromBody] UpdateAccountsSettingsRequest request, [FromServices] IAccountsAccess access, CancellationToken ct)
        => Ok(ApiResponse<AccountsSettingsDto>.SuccessResponse(await access.UpdateSettingsAsync(request, this.Actor(), ct), "Saved"));

    /// <summary>SMS daily cap and security alert thresholds. Takes effect within 30 seconds.</summary>
    [HttpGet("settings/security")]
    [ProducesResponseType(typeof(ApiResponse<KultVibe.Application.Admin.SecuritySettingsDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SecuritySettings([FromServices] KultVibe.Application.Admin.ISecuritySettings settings, CancellationToken ct)
        => Ok(ApiResponse<KultVibe.Application.Admin.SecuritySettingsDto>.SuccessResponse(await settings.GetAsync(ct)));

    [HttpPut("settings/security")]
    [ProducesResponseType(typeof(ApiResponse<KultVibe.Application.Admin.SecuritySettingsDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveSecuritySettings([FromBody] KultVibe.Application.Admin.UpdateSecuritySettingsRequest request, [FromServices] KultVibe.Application.Admin.ISecuritySettings settings, CancellationToken ct)
        => Ok(ApiResponse<KultVibe.Application.Admin.SecuritySettingsDto>.SuccessResponse(await settings.UpdateAsync(request, this.Actor(), ct), "Saved"));

    /// <summary>Public stat block thresholds: below one, the page shows qualitative copy instead of the number.</summary>
    [HttpGet("settings/display")]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<KultVibe.Application.Admin.DisplayThresholdDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> DisplaySettings([FromServices] KultVibe.Application.Admin.IDisplayThresholds thresholds, CancellationToken ct)
        => Ok(ApiResponse<IReadOnlyList<KultVibe.Application.Admin.DisplayThresholdDto>>.SuccessResponse(await thresholds.GetAsync(ct)));

    [HttpPut("settings/display")]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<KultVibe.Application.Admin.DisplayThresholdDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveDisplaySettings([FromBody] KultVibe.Application.Admin.SaveDisplayThresholdsRequest request, [FromServices] KultVibe.Application.Admin.IDisplayThresholds thresholds, CancellationToken ct)
        => Ok(ApiResponse<IReadOnlyList<KultVibe.Application.Admin.DisplayThresholdDto>>.SuccessResponse(await thresholds.UpdateAsync(request, this.Actor(), ct), "Saved"));

    [HttpGet("audit")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<AuditLogDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Audit([FromServices] IAdminService admin, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
        => Ok(ApiResponse<PagedResult<AuditLogDto>>.SuccessResponse(await admin.AuditAsync(new PageQuery { Page = page, PageSize = pageSize }, ct)));

    [HttpGet("ai/budgets")]
    [ProducesResponseType(typeof(ApiResponse<AiBudgetDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> AiBudgets([FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<AiBudgetDto[]>.SuccessResponse(await admin.AiBudgetsAsync(ct)));

    /// <summary>Monthly limit and kill switch for one AI feature.</summary>
    [HttpPut("ai/budgets/{feature}")]
    [ProducesResponseType(typeof(ApiResponse<AiBudgetDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SaveAiBudget(string feature, [FromBody] SaveAiBudgetRequest request, [FromServices] IAdminService admin, CancellationToken ct)
        => Ok(ApiResponse<AiBudgetDto>.SuccessResponse(await admin.SaveAiBudgetAsync(feature, request, this.Actor(), ct), "Saved"));
}

/// <summary>Runtime switches for the web app. Public and cacheable: changing the accounts mode needs no Vercel redeploy.</summary>
[ApiController]
[Route("api/public")]
[AllowAnonymous]
public class PublicConfigController : ControllerBase
{
    [HttpGet("config")]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(Duration = 30, Location = ResponseCacheLocation.Any)]
    [ProducesResponseType(typeof(ApiResponse<PublicConfigDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Config([FromServices] IAccountsAccess access, [FromServices] Microsoft.Extensions.Options.IOptions<AccountFeatures> features,
        [FromServices] KultVibe.Application.Compete.IFormatFlags formats, [FromServices] KultVibe.Application.Admin.IDisplayThresholds thresholds, CancellationToken ct)
    {
        var mode = await access.GetModeAsync(ct);
        var stat = await thresholds.ValuesAsync(ct);
        var f = features.Value;
        var turnstile = HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Features:Turnstile");
        return Ok(ApiResponse<PublicConfigDto>.SuccessResponse(new PublicConfigDto
        {
            AccountsMode = mode.ToString(),
            PhoneVerification = f.PhoneVerification,
            Turnstile = turnstile,
            OAuthGoogle = mode == AccountsMode.Open && f.OAuthGoogle,
            OAuthDiscord = mode == AccountsMode.Open && f.OAuthDiscord,
            EnabledFormats = formats.Enabled(),
            StatThresholds = new Dictionary<string, int>(stat),
        }));
    }
}
