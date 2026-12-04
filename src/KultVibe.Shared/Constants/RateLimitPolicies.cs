namespace KultVibe.Shared.Constants;

public static class RateLimitPolicies
{
    /// <summary>Applied to POST /api/waitlist. Master Plan 2.2: 429 after repeated signup attempts.</summary>
    public const string WaitlistSignup = "waitlist-signup";

    /// <summary>
    /// Applied to GET /api/waitlist/exists/{email}. Strict per-IP limit so the endpoint
    /// cannot be used to enumerate which emails are on the waitlist.
    /// </summary>
    public const string WaitlistExists = "waitlist-exists";

    /// <summary>Requests allowed per IP per window on the exists endpoint.</summary>
    public const int WaitlistExistsPermitLimit = 5;

    /// <summary>Window length, in minutes, for the exists endpoint limit.</summary>
    public const int WaitlistExistsWindowMinutes = 15;

    // Identity module: per-IP limits. Per-email limits live in the auth service.
    public const string AuthRegister = "auth-register";
    public const string AuthOtp = "auth-otp";
    public const string AuthLogin = "auth-login";
    public const string AuthPassword = "auth-password";
    public const string AuthSession = "auth-session";

    // Phase 2 modules (Prompt 3): per-IP limits.
    public const string Search = "search";
    public const string PhoneOtp = "phone-otp";
    public const string Webhook = "webhook";
    public const string UserWrite = "user-write";
    public const string PublicRead = "public-read";
}
