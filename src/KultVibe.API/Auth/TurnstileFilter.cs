using KultVibe.Infrastructure.Identity;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace KultVibe.API.Auth;

/// <summary>
/// Bot check on abuse-prone forms (register, login, code resend, forgot password, waitlist, SMS codes).
/// The browser sends the Turnstile token in the X-Turnstile-Token header and the server verifies it with
/// Cloudflare. Does nothing while Features:Turnstile is false.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresTurnstileAttribute : Attribute, IAsyncActionFilter
{
    public const string HeaderName = "X-Turnstile-Token";
    public const string FailureCode = "TurnstileFailed";
    public const string FailureMessage = "Please complete the security check and try again.";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!http.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("Features:Turnstile")) { await next(); return; }

        var token = http.Request.Headers[HeaderName].FirstOrDefault();
        var verifier = http.RequestServices.GetRequiredService<ITurnstileVerifier>();
        if (string.IsNullOrWhiteSpace(token) || !await verifier.VerifyAsync(token, http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted))
        {
            context.Result = new BadRequestObjectResult(ApiResponse.FailureResponse(FailureMessage, new List<string> { FailureCode }));
            return;
        }
        await next();
    }
}
