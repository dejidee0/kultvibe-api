namespace KultVibe.Application.Identity;

/// <summary>POST /api/auth/register. Handle, user type and company can also be set later in onboarding.</summary>
public sealed class RegisterRequest
{
    public string Email { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string? Handle { get; init; }
    /// <summary>Gamer, Creator or Brand. Missing means Gamer.</summary>
    public string? UserType { get; init; }
    /// <summary>Required when UserType is Brand.</summary>
    public string? CompanyName { get; init; }
    public string[]? Interests { get; init; }
    /// <summary>The ?ref= value from the link the person arrived on: a member's code or a channel tag.</summary>
    public string? ReferralCode { get; init; }
    /// <summary>Optional explicit channel; otherwise derived from ReferralCode.</summary>
    public string? Source { get; init; }
    /// <summary>Required: "I'm 18 or older and I agree to the Terms and Privacy Policy".</summary>
    public bool AcceptTerms { get; init; }
    /// <summary>Optional marketing emails, off unless ticked.</summary>
    public bool MarketingConsent { get; init; }
}

public sealed class VerifyOtpRequest
{
    public string Email { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
}

public sealed class ResendOtpRequest
{
    public string Email { get; init; } = string.Empty;
}

public sealed class LoginRequest
{
    public string Email { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
}

public sealed class ForgotPasswordRequest
{
    public string Email { get; init; } = string.Empty;
}

public sealed class ResetPasswordRequest
{
    public string Email { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string NewPassword { get; init; } = string.Empty;
}

/// <summary>PATCH /api/users/me. Every field is optional; only sent fields change.</summary>
public sealed class UpdateProfileRequest
{
    public string? Handle { get; init; }
    public string? UserType { get; init; }
    public string? CompanyName { get; init; }
    public string[]? Games { get; init; }
    /// <summary>Lagos, Abuja, Port Harcourt, Ibadan or Other.</summary>
    public string? City { get; init; }
    public string[]? Interests { get; init; }
    /// <summary>Up to 280 characters. Empty string clears it.</summary>
    public string? Bio { get; init; }
    /// <summary>One of the six geopolitical zones. Empty string clears it.</summary>
    public string? Region { get; init; }
    public string? MainGame { get; init; }
    /// <summary>True on the last onboarding step.</summary>
    public bool? CompleteOnboarding { get; init; }
    /// <summary>Marketing emails on or off. Null leaves it as it is.</summary>
    public bool? MarketingConsent { get; init; }
}

/// <summary>POST /api/users/me/password. Every session, this one included, is signed out afterwards.</summary>
public sealed class ChangePasswordRequest
{
    public string CurrentPassword { get; init; } = string.Empty;
    public string NewPassword { get; init; } = string.Empty;
}

public sealed class OAuthExchangeRequest
{
    public string Code { get; init; } = string.Empty;
}

public sealed class BootstrapAdminRequest
{
    public string Email { get; init; } = string.Empty;
}

/// <summary>The signed-in user, as returned by /api/auth/me and every sign-in endpoint.</summary>
public sealed class UserDto
{
    public Guid Id { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? Handle { get; init; }
    public string UserType { get; init; } = string.Empty;
    public string? CompanyName { get; init; }
    public string[] Roles { get; init; } = Array.Empty<string>();
    public string[] Interests { get; init; } = Array.Empty<string>();
    public string[] Games { get; init; } = Array.Empty<string>();
    public string? City { get; init; }
    public bool EmailVerified { get; init; }
    public bool Onboarded { get; init; }
    public DateTime CreatedAt { get; init; }
    public string? Bio { get; init; }
    public string? AvatarUrl { get; init; }
    public string? Region { get; init; }
    public string? MainGame { get; init; }
    /// <summary>Masked (last three digits hidden). Null until verified.</summary>
    public string? PhoneMasked { get; init; }
    public bool PhoneVerified { get; init; }
    public bool IsFoundingMember { get; init; }
    public int? FoundingNumber { get; init; }
    public string? ReferralCode { get; init; }
    public bool MarketingConsent { get; init; }
    public string? TermsVersion { get; init; }
    /// <summary>Admins and referees: their admin/referee screens need TOTP MFA (set up on first use).</summary>
    public bool MfaRequired { get; init; }
}

/// <summary>Body of a successful sign-in. The refresh token is never in a body: it is an HttpOnly cookie.</summary>
public sealed class AuthResponse
{
    public string AccessToken { get; init; } = string.Empty;
    public DateTime AccessTokenExpiresAt { get; init; }
    public UserDto User { get; init; } = new();
}

/// <summary>Internal result: the response body plus the refresh token the controller puts in the cookie.</summary>
public sealed record AuthSession(AuthResponse Response, string RefreshToken, DateTime RefreshTokenExpiresAt);

/// <summary>Body for endpoints that deliberately say the same thing whatever happened.</summary>
public sealed class GenericAuthMessage
{
    public string Message { get; init; } = string.Empty;
}

/// <summary>The Terms and Privacy Policy a new account accepts (docs/legal in Kultvibe-web).</summary>
public static class LegalTerms
{
    /// <summary>Publish date of the accepted version; the web app shows the same date as "Last updated".</summary>
    public const string Version = "2026-12-06";
    /// <summary>Stable text: the register form maps "Terms" in a 400 to the consent checkbox.</summary>
    public const string MustAcceptMessage = "Confirm you're 18 or older and accept the Terms and Privacy Policy";
}
