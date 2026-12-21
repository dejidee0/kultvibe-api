using System.Text.RegularExpressions;
using KultVibe.API.Auth;
using KultVibe.Application.Common;
using KultVibe.Application.Compete;
using KultVibe.Application.Identity;
using KultVibe.Application.Profiles;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;

namespace KultVibe.API.Controllers;

// Tournament engine endpoints (Prompt 6). Every route names a policy or is an allow-listed anonymous read.

internal static partial class EngineRequest
{
    /// <summary>Device fingerprint sent by the web app (anti-cheat flag only). Anything unexpected is ignored.</summary>
    public const string DeviceHeader = "X-Device-Id";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex DevicePattern();

    public static string? Device(this ControllerBase c)
    {
        var value = c.Request.Headers[DeviceHeader].ToString();
        return DevicePattern().IsMatch(value) ? value : null;
    }

    public static string? Ip(this ControllerBase c) => c.HttpContext.Connection.RemoteIpAddress?.ToString();
}

/// <summary>Live bracket (public) and check-in.</summary>
[ApiController]
[Route("api/tournaments/{id:guid}")]
public class TournamentEngineController : ControllerBase
{
    private readonly ITournamentEngine _engine;
    public TournamentEngineController(ITournamentEngine engine) => _engine = engine;

    /// <summary>The bracket, standings and champion. Signed-in viewers get their own entry id to highlight their path.</summary>
    [AllowAnonymous]
    [HttpGet("bracket")]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ProducesResponseType(typeof(ApiResponse<BracketDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Bracket(Guid id, CancellationToken ct)
        => Ok(ApiResponse<BracketDto>.SuccessResponse(await _engine.BracketAsync(id, User.OptionalUserId(), ct)));

    /// <summary>Check in (solo player or squad captain). Open from CheckInWindowMinutes before the start until the start.</summary>
    [HttpPost("check-in")]
    [RequiresAccountsOpen]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CheckIn(Guid id, [FromServices] ITournamentService tournaments, CancellationToken ct)
    {
        await _engine.CheckInAsync(id, User.GetUserId(), ct);
        return Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.GetAsync(id, User.GetUserId(), ct), "You're checked in"));
    }

    /// <summary>Squad registration: the captain registers a team (solo tournaments ignore the body).</summary>
    [HttpPost("entries")]
    [RequiresAccountsOpen]
    [Authorize(Policy = AuthPolicies.SignedIn)]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<TournamentDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RegisterEntry(Guid id, [FromBody] RegisterEntryRequest request, [FromServices] ITournamentService tournaments, CancellationToken ct)
        => Ok(ApiResponse<TournamentDetailDto>.SuccessResponse(await tournaments.RegisterEntryAsync(id, User.GetUserId(), request, ct), "You're registered"));
}

/// <summary>C3 match room: ready, submit with evidence, dispute.</summary>
[ApiController]
[Route("api/matches/{id:guid}")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class MatchRoomController : ControllerBase
{
    private readonly IMatchFlowService _flow;
    public MatchRoomController(IMatchFlowService flow) => _flow = flow;
    private Guid Me => User.GetUserId();

    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<MatchRoomDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        => Ok(ApiResponse<MatchRoomDto>.SuccessResponse(await _flow.RoomAsync(id, Me, ct)));

    [HttpPost("ready")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<MatchRoomDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Ready(Guid id, CancellationToken ct)
        => Ok(ApiResponse<MatchRoomDto>.SuccessResponse(await _flow.ReportReadyAsync(id, Me, ct), "Ready"));

    /// <summary>Signed upload for one screenshot (Cloudinary authenticated type). Send type and phash with the upload.</summary>
    [HttpPost("evidence/signature")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<EvidenceUploadSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> EvidenceSignature(Guid id, CancellationToken ct)
        => Ok(ApiResponse<EvidenceUploadSignatureDto>.SuccessResponse(await _flow.EvidenceSignatureAsync(id, Me, ct)));

    /// <summary>Your side's score and at least one screenshot. Matching scores confirm; different scores open a dispute.</summary>
    [HttpPost("result")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<MatchRoomDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Submit(Guid id, [FromBody] SubmitResultRequest request, CancellationToken ct)
        => Ok(ApiResponse<MatchRoomDto>.SuccessResponse(await _flow.SubmitAsync(id, Me, request, this.Ip(), this.Device(), ct), "Result submitted"));

    [HttpPost("dispute")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<MatchRoomDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Dispute(Guid id, [FromBody] OpenDisputeRequest request, CancellationToken ct)
        => Ok(ApiResponse<MatchRoomDto>.SuccessResponse(await _flow.OpenDisputeAsync(id, Me, request, ct), "Dispute opened"));

    /// <summary>Short-lived signed links to the screenshots (players in the match, the assigned referee, admins).</summary>
    [HttpGet("evidence")]
    [ProducesResponseType(typeof(ApiResponse<EvidenceDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Evidence(Guid id, CancellationToken ct)
        => Ok(ApiResponse<EvidenceDto[]>.SuccessResponse(await _flow.EvidenceAsync(id, Me, ct)));
}

/// <summary>Dashboard "My next match".</summary>
[ApiController]
[Route("api/users/me")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class MyTournamentMatchesController : ControllerBase
{
    [HttpGet("tournament-matches")]
    [ProducesResponseType(typeof(ApiResponse<MyMatchDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get([FromServices] ITournamentEngine engine, CancellationToken ct)
        => Ok(ApiResponse<MyMatchDto[]>.SuccessResponse(await engine.MyMatchesAsync(User.GetUserId(), ct)));
}

/// <summary>G1-G8: organisations run their own tournaments. Non-members get 404; members without the right get 403.</summary>
[ApiController]
[Route("api/orgs")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.SignedIn)]
public class OrganisationsController : ControllerBase
{
    private readonly IOrganisationService _orgs;
    private readonly ITournamentEngine _engine;
    private readonly IMatchFlowService _flow;

    public OrganisationsController(IOrganisationService orgs, ITournamentEngine engine, IMatchFlowService flow)
    {
        _orgs = orgs; _engine = engine; _flow = flow;
    }

    private Guid Me => User.GetUserId();

    /// <summary>Apply for an organisation (an admin approves it before it can publish).</summary>
    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status201Created)]
    public async Task<IActionResult> Apply([FromBody] SaveOrganisationRequest request, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<OrganisationDto>.SuccessResponse(await _orgs.ApplyAsync(Me, request, ct), "Application sent"));

    [HttpGet("mine")]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto[]>.SuccessResponse(await _orgs.MineAsync(Me, ct)));

    [HttpGet("{slug}")]
    [ProducesResponseType(typeof(ApiResponse<OrgHomeDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Home(string slug, CancellationToken ct)
        => Ok(ApiResponse<OrgHomeDto>.SuccessResponse(await _orgs.HomeAsync(slug, Me, ct)));

    [HttpPut("{slug}")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string slug, [FromBody] SaveOrganisationRequest request, CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto>.SuccessResponse(await _orgs.UpdateAsync(slug, Me, request, ct), "Saved"));

    [HttpPost("{slug}/archive")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Archive(string slug, CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto>.SuccessResponse(await _orgs.ArchiveAsync(slug, Me, ct), "Organisation archived"));

    [HttpPost("{slug}/logo/signature")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<AvatarUploadSignatureDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> LogoSignature(string slug, CancellationToken ct)
        => Ok(ApiResponse<AvatarUploadSignatureDto>.SuccessResponse(await _orgs.LogoSignatureAsync(slug, Me, ct)));

    [HttpPut("{slug}/logo")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ConfirmLogo(string slug, [FromBody] ConfirmAvatarRequest request, CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto>.SuccessResponse(await _orgs.ConfirmLogoAsync(slug, Me, request.PublicId, ct), "Logo saved"));

    [HttpGet("{slug}/members")]
    [ProducesResponseType(typeof(ApiResponse<OrgMemberDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Members(string slug, CancellationToken ct)
        => Ok(ApiResponse<OrgMemberDto[]>.SuccessResponse(await _orgs.MembersAsync(slug, Me, ct)));

    [HttpPost("{slug}/members")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrgMemberDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> AddMember(string slug, [FromBody] OrgMemberRequest request, CancellationToken ct)
        => Ok(ApiResponse<OrgMemberDto[]>.SuccessResponse(await _orgs.AddMemberAsync(slug, Me, request, ct), "Member added"));

    [HttpDelete("{slug}/members/{userId:guid}")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<OrgMemberDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RemoveMember(string slug, Guid userId, CancellationToken ct)
        => Ok(ApiResponse<OrgMemberDto[]>.SuccessResponse(await _orgs.RemoveMemberAsync(slug, Me, userId, ct), "Member removed"));

    [HttpGet("{slug}/tournaments")]
    [ProducesResponseType(typeof(ApiResponse<OrgTournamentRowDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Tournaments(string slug, CancellationToken ct)
        => Ok(ApiResponse<OrgTournamentRowDto[]>.SuccessResponse(await _orgs.TournamentsAsync(slug, Me, ct)));

    /// <summary>G4 wizard: creates a draft. Publish it from the run-day console.</summary>
    [HttpPost("{slug}/tournaments")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateTournament(string slug, [FromBody] SaveOrgTournamentRequest request, CancellationToken ct)
        => StatusCode(StatusCodes.Status201Created, ApiResponse<ManageTournamentDto>.SuccessResponse(await _orgs.CreateTournamentAsync(slug, Me, request, this.Ip(), ct), "Draft saved"));

    [HttpPut("{slug}/tournaments/{id:guid}")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateTournament(string slug, Guid id, [FromBody] SaveOrgTournamentRequest request, CancellationToken ct)
        => Ok(ApiResponse<ManageTournamentDto>.SuccessResponse(await _orgs.UpdateTournamentAsync(slug, id, Me, request, this.Ip(), ct), "Tournament saved"));

    /// <summary>G5 run-day console.</summary>
    [HttpGet("{slug}/tournaments/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Manage(string slug, Guid id, CancellationToken ct)
        => Ok(ApiResponse<ManageTournamentDto>.SuccessResponse(await _orgs.ManageAsync(slug, id, Me, ct)));

    private async Task<IActionResult> RunAsync(string slug, Guid id, Func<AdminActor, Task> action, string message, CancellationToken ct)
    {
        var actor = await _orgs.AuthorizeTournamentAsync(slug, id, Me, this.Ip(), ct);
        await action(actor);
        return Ok(ApiResponse<ManageTournamentDto>.SuccessResponse(await _orgs.ManageAsync(slug, id, Me, ct), message));
    }

    [HttpPost("{slug}/tournaments/{id:guid}/publish")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> Publish(string slug, Guid id, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.PublishAsync(id, a, ct), "Published", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/close-registration")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> CloseRegistration(string slug, Guid id, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.CloseRegistrationAsync(id, a, ct), "Registration closed", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/check-in/open")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> OpenCheckIn(string slug, Guid id, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.OpenCheckInAsync(id, a, ct), "Check-in is open", ct);

    /// <summary>Removes entries that did not check in, seeds by ELO and draws the bracket.</summary>
    [HttpPost("{slug}/tournaments/{id:guid}/go-live")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> GoLive(string slug, Guid id, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.GoLiveAsync(id, a, ct), "Live: the bracket is drawn", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/cancel")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> Cancel(string slug, Guid id, [FromBody] CancelTournamentRequest request, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.CancelAsync(id, request.Reason, a, ct), "Tournament cancelled", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/prize-paid")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> PrizePaid(string slug, Guid id, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.MarkPrizePaidAsync(id, a, ct), "Prize marked paid", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/entries/{entryId:guid}/check-in")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> ForceCheckIn(string slug, Guid id, Guid entryId, CancellationToken ct)
        => RunAsync(slug, id, a => _engine.ForceCheckInAsync(id, entryId, a, ct), "Checked in", ct);

    /// <summary>After the no-show window: award the match to the side that showed up. Walkovers never change ELO.</summary>
    [HttpPost("{slug}/tournaments/{id:guid}/matches/{matchId:guid}/walkover")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> Walkover(string slug, Guid id, Guid matchId, [FromBody] WalkoverRequest request, CancellationToken ct)
        => RunAsync(slug, id, a => _flow.AwardWalkoverAsync(id, matchId, request.WinnerEntryId, a, ct), "Walkover awarded", ct);

    [HttpPost("{slug}/tournaments/{id:guid}/matches/{matchId:guid}/double-disqualify")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<ManageTournamentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> DoubleDisqualify(string slug, Guid id, Guid matchId, CancellationToken ct)
        => RunAsync(slug, id, a => _flow.DoubleDisqualifyAsync(id, matchId, a, ct), "Both sides disqualified", ct);

    [HttpGet("{slug}/disputes")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<DisputeRowDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Disputes(string slug, [FromQuery] PageQuery page, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<DisputeRowDto>>.SuccessResponse(await _orgs.DisputesAsync(slug, Me, page, ct)));

    [HttpGet("{slug}/analytics")]
    [ProducesResponseType(typeof(ApiResponse<OrgAnalyticsDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Analytics(string slug, CancellationToken ct)
        => Ok(ApiResponse<OrgAnalyticsDto>.SuccessResponse(await _orgs.AnalyticsAsync(slug, Me, ct)));
}

/// <summary>H1/H3/H4: referees (role and fresh MFA). Scope and conflict checks run on every call.</summary>
[ApiController]
[Route("api/referee")]
[RequiresAccountsOpen]
[Authorize(Policy = AuthPolicies.Referee)]
public class RefereeController : ControllerBase
{
    private readonly IDisputeService _disputes;
    public RefereeController(IDisputeService disputes) => _disputes = disputes;
    private Guid Me => User.GetUserId();

    /// <summary>Unclaimed disputes you may take, most urgent first.</summary>
    [HttpGet("queue")]
    [ProducesResponseType(typeof(ApiResponse<RefereeQueueDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Queue([FromQuery] string? game, CancellationToken ct)
        => Ok(ApiResponse<RefereeQueueDto>.SuccessResponse(await _disputes.QueueAsync(Me, game, ct)));

    [HttpGet("cases")]
    [ProducesResponseType(typeof(ApiResponse<DisputeRowDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Cases(CancellationToken ct)
        => Ok(ApiResponse<DisputeRowDto[]>.SuccessResponse(await _disputes.MyCasesAsync(Me, ct)));

    [HttpGet("history")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<DisputeRowDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> History([FromQuery] PageQuery page, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<DisputeRowDto>>.SuccessResponse(await _disputes.HistoryAsync(Me, page, ct)));

    [HttpGet("disputes/{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<DisputeDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Detail(Guid id, CancellationToken ct)
        => Ok(ApiResponse<DisputeDetailDto>.SuccessResponse(await _disputes.DetailAsync(id, Me, ct)));

    [HttpPost("disputes/{id:guid}/claim")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<DisputeDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Claim(Guid id, CancellationToken ct)
        => Ok(ApiResponse<DisputeDetailDto>.SuccessResponse(await _disputes.ClaimAsync(id, Me, ct), "Claimed"));

    /// <summary>Rule a winner (and score) or order a replay. The reason is mandatory and shown to both sides.</summary>
    [HttpPost("disputes/{id:guid}/ruling")]
    [EnableRateLimiting(RateLimitPolicies.UserWrite)]
    [ProducesResponseType(typeof(ApiResponse<DisputeDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Rule(Guid id, [FromBody] RuleDisputeRequest request, CancellationToken ct)
        => Ok(ApiResponse<DisputeDetailDto>.SuccessResponse(await _disputes.RuleAsync(id, Me, request, this.Ip(), ct), "Ruling recorded"));
}

/// <summary>Admin: approve organisations, grant and revoke referees, oversee disputes and missed SLAs.</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = IdentityModule.AdminPolicy)]
public class AdminEngineController : ControllerBase
{
    [HttpGet("organisations")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<OrganisationDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Organisations([FromQuery] string? status, [FromQuery] PageQuery page, [FromServices] IOrganisationService orgs, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<OrganisationDto>>.SuccessResponse(await orgs.AdminListAsync(status, page, ct)));

    [HttpPost("organisations/{id:guid}/approve")]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Approve(Guid id, [FromServices] IOrganisationService orgs, CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto>.SuccessResponse(await orgs.ApproveAsync(id, this.Actor(), ct), "Organisation approved"));

    [HttpPost("organisations/{id:guid}/reject")]
    [ProducesResponseType(typeof(ApiResponse<OrganisationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Reject(Guid id, [FromBody] ReviewOrganisationRequest request, [FromServices] IOrganisationService orgs, CancellationToken ct)
        => Ok(ApiResponse<OrganisationDto>.SuccessResponse(await orgs.RejectAsync(id, request, this.Actor(), ct), "Organisation rejected"));

    [HttpGet("referees")]
    [ProducesResponseType(typeof(ApiResponse<RefereeDto[]>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Referees([FromServices] IRefereeAdminService referees, CancellationToken ct)
        => Ok(ApiResponse<RefereeDto[]>.SuccessResponse(await referees.ListAsync(ct)));

    /// <summary>Grant the Referee role (if needed) and set where they may rule: all organisations or a list.</summary>
    [HttpPut("referees")]
    [ProducesResponseType(typeof(ApiResponse<RefereeDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> SetReferee([FromBody] SetRefereeRequest request, [FromServices] IRefereeAdminService referees, CancellationToken ct)
        => Ok(ApiResponse<RefereeDto>.SuccessResponse(await referees.SetAsync(request, this.Actor(), ct), "Referee saved"));

    [HttpDelete("referees/{userId:guid}")]
    [ProducesResponseType(typeof(ApiResponse<object?>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RevokeReferee(Guid userId, [FromServices] IRefereeAdminService referees, CancellationToken ct)
    {
        await referees.RevokeAsync(userId, this.Actor(), ct);
        return Ok(ApiResponse.SuccessResponse("Referee removed"));
    }

    /// <summary>All disputes: status open, unclaimed, missed (SLA), ruled, closed or all.</summary>
    [HttpGet("disputes")]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<DisputeRowDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Disputes([FromQuery] string? status, [FromQuery] PageQuery page, [FromServices] IDisputeService disputes, CancellationToken ct)
        => Ok(ApiResponse<PagedResult<DisputeRowDto>>.SuccessResponse(await disputes.AdminListAsync(status, page, ct)));

    [HttpPost("disputes/{id:guid}/assign")]
    [ProducesResponseType(typeof(ApiResponse<DisputeRowDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Assign(Guid id, [FromBody] AssignDisputeRequest request, [FromServices] IDisputeService disputes, CancellationToken ct)
        => Ok(ApiResponse<DisputeRowDto>.SuccessResponse(await disputes.AssignAsync(id, request, this.Actor(), ct), "Referee assigned"));
}
