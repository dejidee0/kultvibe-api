namespace KultVibe.Api.Tests.Security;

/// <summary>
/// THE reviewed list of endpoints anyone can call without signing in. The auth coverage test fails
/// if an endpoint is [AllowAnonymous] but missing here, if an entry here no longer exists, or if any
/// endpoint has neither [AllowAnonymous] nor [Authorize(Policy = ...)].
/// Adding a line here is a security decision: say why in the comment next to it.
/// </summary>
public static class AnonymousEndpoints
{
    public static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>
    {
        // Accounts: signing up and in cannot require being signed in. Each is rate limited per IP and per email.
        ["POST api/auth/register"] = "create an account; same reply whether or not the email exists",
        ["POST api/auth/verify-otp"] = "verify the emailed code; signs in",
        ["POST api/auth/resend-otp"] = "resend the code; one per minute per email",
        ["POST api/auth/login"] = "sign in; lockout with backoff",
        ["POST api/auth/refresh"] = "rotates the HttpOnly refresh cookie; needs the anti-forgery header and an allowed Origin",
        ["POST api/auth/logout"] = "ends the cookie session; needs the anti-forgery header and an allowed Origin",
        ["POST api/auth/forgot-password"] = "emails a reset code; same reply whether or not the email exists",
        ["POST api/auth/reset-password"] = "sets a new password with the emailed code",
        // OAuth (off until configured): the provider round trip happens before there is a session.
        ["GET api/auth/oauth/providers"] = "which sign-in buttons to show",
        ["GET api/auth/oauth/{provider}/start"] = "redirect to Google/Discord with state + PKCE",
        ["GET api/auth/oauth/{provider}/callback"] = "provider callback; issues a one-time exchange code",
        ["POST api/auth/oauth/exchange"] = "swap the one-time code for a session",
        // Waitlist (Phase 1, public by design).
        ["POST api/waitlist"] = "join the waitlist",
        ["GET api/waitlist/count"] = "homepage social proof",
        ["GET api/waitlist/exists/{email}"] = "duplicate check; 5 per IP per 15 minutes",
        // Uptime monitoring. /api/health/ready (database check) is admin-only.
        ["GET api/health"] = "liveness, no internals",
        ["HEAD api/health"] = "liveness for HEAD monitors",
        // Public browsing: no private fields in these responses.
        ["GET api/tournaments"] = "public tournament list",
        ["GET api/tournaments/featured"] = "homepage banner",
        ["GET api/tournaments/{id:guid}"] = "public tournament page (community link only for registered players)",
        ["GET api/tournaments/{id:guid}/bracket"] = "public live bracket (entries, scores, standings; drafts 404 unless you run them)",
        ["GET api/leaderboards"] = "public leaderboard",
        ["GET api/leaderboards/cities"] = "city rivalry board",
        ["GET api/leaderboards/recruiters"] = "top recruiters board",
        ["GET api/leaderboards/tiers"] = "tier ladder",
        ["GET api/players/{handle}"] = "public profile",
        ["GET api/search"] = "public search",
        ["GET api/public/config"] = "runtime switches (accounts mode, Turnstile, feature flags)",
        // Machine-to-machine: authenticated by HMAC signature, not by a session.
        ["POST api/webhooks/termii"] = "SMS delivery reports, HMAC-SHA512 signed",
    };
}
