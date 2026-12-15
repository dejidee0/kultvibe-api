using FluentValidation;
using KultVibe.Application.Admin;
using KultVibe.Domain.Common;
using KultVibe.Domain.Enums;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using Microsoft.Extensions.Logging;
using ValidationException = KultVibe.Domain.Exceptions.ValidationException;

namespace KultVibe.Application.Identity;

public interface IAuthService
{
    Task<GenericAuthMessage> RegisterAsync(RegisterRequest request, string? ip, CancellationToken ct = default);
    Task<AuthSession> VerifyEmailAsync(VerifyOtpRequest request, string? ip, CancellationToken ct = default);
    Task<GenericAuthMessage> ResendVerificationAsync(ResendOtpRequest request, string? ip = null, CancellationToken ct = default);
    Task<AuthSession> LoginAsync(LoginRequest request, string? ip, CancellationToken ct = default);
    Task<AuthSession> RefreshAsync(string? refreshToken, string? ip, CancellationToken ct = default);
    Task LogoutAsync(string? refreshToken, CancellationToken ct = default);
    Task<GenericAuthMessage> ForgotPasswordAsync(ForgotPasswordRequest request, string? ip = null, CancellationToken ct = default);
    Task<GenericAuthMessage> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default);
    Task<UserDto> GetMeAsync(Guid userId, CancellationToken ct = default);
    Task<UserDto> UpdateProfileAsync(Guid userId, UpdateProfileRequest request, CancellationToken ct = default);
    Task<AuthSession> CreateSessionAsync(User user, Guid? familyId, string? ip, CancellationToken ct = default);
    Task<UserDto> BootstrapAdminAsync(BootstrapAdminRequest request, CancellationToken ct = default);
    /// <summary>After a passed MFA check: rotates this session's refresh token with the MFA time stamped on it.</summary>
    Task<AuthSession> ElevateSessionAsync(Guid userId, string? refreshToken, string? ip, CancellationToken ct = default);
    /// <summary>"Sign out all devices": revokes every refresh token and every access token issued so far.</summary>
    Task SignOutEverywhereAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Checks the current password, sets the new one and signs out every session.</summary>
    Task<GenericAuthMessage> ChangePasswordAsync(Guid userId, ChangePasswordRequest request, CancellationToken ct = default);
}

/// <summary>
/// Email + password accounts with OTP verification and rotating refresh tokens (TDD sections 3 and 9).
/// Sign-in, registration and reset answer the same way whether or not an account exists.
/// </summary>
public sealed class AuthService : IAuthService
{
    public const string CodeSentMessage = "Check your email for a 6-digit code. It expires in 10 minutes.";
    public const string InvalidCodeMessage = "That code is invalid or has expired. Request a new one.";
    public const string InvalidLoginMessage = "Invalid email or password";
    public const string SessionExpiredMessage = "Your session has ended. Please sign in again.";
    public const string ResetSentMessage = "If that email has a KultVibe account, we sent a reset code to it.";
    public const string PasswordResetMessage = "Password updated. You have been signed out on every other device.";
    public const string PasswordChangedMessage = "Password changed. Sign in again on each of your devices.";
    public const string WrongPasswordMessage = "Your current password is not correct";
    public const string TooManyAttemptsMessage = "Too many attempts. Please try again later.";
    public const string ResendWaitMessage = "Please wait a minute before requesting another code.";
    public const string NotVerifiedCode = "EmailNotVerified";
    public const string AccountTypeLockedMessage = "Account type is chosen during onboarding and can't be changed here. Contact support.";

    private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    private const int MaxCodesPerHour = 5;
    public const int MaxEmailCodesPerDay = 15;
    public const int MaxEmailCodesPerIpHour = 20;
    public const int MaxEmailCodesPerIpDay = 50;

    private readonly IIdentityRepository _repo;
    private readonly IPasswordService _passwords;
    private readonly IAccessTokenIssuer _tokens;
    private readonly ISecretGenerator _secrets;
    private readonly IAttemptThrottle _throttle;
    private readonly IAuthEmailSender _email;
    private readonly TimeProvider _time;
    private readonly ILogger<AuthService> _logger;
    private readonly IValidator<RegisterRequest> _registerValidator;
    private readonly IValidator<VerifyOtpRequest> _verifyValidator;
    private readonly IValidator<ResendOtpRequest> _resendValidator;
    private readonly IValidator<LoginRequest> _loginValidator;
    private readonly IValidator<ForgotPasswordRequest> _forgotValidator;
    private readonly IValidator<ResetPasswordRequest> _resetValidator;
    private readonly IValidator<UpdateProfileRequest> _profileValidator;
    private readonly IAccountLifecycle _lifecycle;
    /// <summary>Null (unit tests) behaves as Open.</summary>
    private readonly IAccountsAccess? _access;
    private readonly ISessionCutoff? _cutoff;
    private readonly ILoginLockout? _lockout;
    private readonly KultVibe.Application.Common.INotificationEmailSender? _ownerAlerts;
    private readonly KultVibe.Application.Common.ISecurityAlerts? _securityAlerts;
    private readonly IFieldProtector? _fields;

    /// <summary>UserDto with the phone decrypted for its masked form.</summary>
    private UserDto Dto(User user) => ToDto(user, _fields.PhoneOf(user));

    public AuthService(
        IIdentityRepository repo, IPasswordService passwords, IAccessTokenIssuer tokens, ISecretGenerator secrets,
        IAttemptThrottle throttle, IAuthEmailSender email, TimeProvider time, ILogger<AuthService> logger,
        IValidator<RegisterRequest> registerValidator, IValidator<VerifyOtpRequest> verifyValidator,
        IValidator<ResendOtpRequest> resendValidator, IValidator<LoginRequest> loginValidator,
        IValidator<ForgotPasswordRequest> forgotValidator, IValidator<ResetPasswordRequest> resetValidator,
        IValidator<UpdateProfileRequest> profileValidator, IAccountLifecycle lifecycle, IAccountsAccess? access = null, ISessionCutoff? cutoff = null,
        ILoginLockout? lockout = null, KultVibe.Application.Common.INotificationEmailSender? ownerAlerts = null, IFieldProtector? fields = null,
        KultVibe.Application.Common.ISecurityAlerts? securityAlerts = null)
    {
        _securityAlerts = securityAlerts;
        _cutoff = cutoff; _lockout = lockout; _ownerAlerts = ownerAlerts; _fields = fields;
        _lifecycle = lifecycle;
        _access = access;
        _repo = repo; _passwords = passwords; _tokens = tokens; _secrets = secrets; _throttle = throttle;
        _email = email; _time = time; _logger = logger;
        _registerValidator = registerValidator; _verifyValidator = verifyValidator; _resendValidator = resendValidator;
        _loginValidator = loginValidator; _forgotValidator = forgotValidator; _resetValidator = resetValidator;
        _profileValidator = profileValidator;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<GenericAuthMessage> RegisterAsync(RegisterRequest request, string? ip, CancellationToken ct = default)
    {
        await ValidateAsync(_registerValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        if (!_throttle.TryRecord($"register:{email}", 5, TimeSpan.FromHours(1)))
            throw new TooManyRequestsException(TooManyAttemptsMessage);
        await _access.EnsureAllowedAsync(email, ct);

        var existing = await _repo.FindUserByEmailAsync(email, ct);
        var handle = request.Handle?.Trim();
        if (handle is not null && await _repo.HandleTakenAsync(handle.ToLowerInvariant(), existing?.Id, ct))
            throw new ConflictException("This handle is taken");

        // A verified (or deleted) account: say exactly what we say for a new one, send nothing.
        if (existing is not null && (existing.IsEmailVerified || existing.DeletedAt is not null))
            return new GenericAuthMessage { Message = CodeSentMessage };

        var user = existing ?? new User { Email = email };
        // An unverified account is re-claimable: whoever reads the inbox finishes verification.
        user.PasswordHash = _passwords.Hash(user, request.Password);
        if (handle is not null) { user.Handle = handle; user.HandleNormalized = handle.ToLowerInvariant(); }
        if (request.UserType is not null) user.UserType = ParseUserType(request.UserType);
        user.CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? user.CompanyName : request.CompanyName.Trim();
        if (request.Interests is not null) user.Interests = CanonicalInterests(request.Interests);
        user.AcceptedTermsAt = Now;
        user.TermsVersion = LegalTerms.Version;
        if (request.MarketingConsent != user.MarketingConsent || (request.MarketingConsent && user.MarketingConsentAt is null))
        {
            user.MarketingConsent = request.MarketingConsent;
            user.MarketingConsentAt = Now;
        }
        if (existing is null) await _lifecycle.ApplySignupRefAsync(user, request.ReferralCode, request.Source, ct);
        if (existing is null) _repo.AddUser(user);
        await _repo.SaveChangesAsync(ct);

        await SendCodeAsync(user, OtpPurpose.VerifyEmail, throwWhenThrottled: false, ct, ip);
        return new GenericAuthMessage { Message = CodeSentMessage };
    }

    public async Task<AuthSession> VerifyEmailAsync(VerifyOtpRequest request, string? ip, CancellationToken ct = default)
    {
        await ValidateAsync(_verifyValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        if (!_throttle.TryRecord($"verify:{email}", 10, TimeSpan.FromMinutes(10)))
            throw new TooManyRequestsException(TooManyAttemptsMessage);
        await _access.EnsureAllowedAsync(email, ct);

        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is null || user.IsEmailVerified || user.DeletedAt is not null)
            throw new ValidationException(InvalidCodeMessage);

        await ConsumeCodeAsync(user, OtpPurpose.VerifyEmail, request.Code, ct);
        user.EmailVerifiedAt = Now;
        await _repo.SaveChangesAsync(ct);
        await _lifecycle.OnVerifiedAsync(user.Id, ct);
        return await CreateSessionAsync(user, null, ip, ct);
    }

    public async Task<GenericAuthMessage> ResendVerificationAsync(ResendOtpRequest request, string? ip = null, CancellationToken ct = default)
    {
        await ValidateAsync(_resendValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        // Throttled per email for every address, known or not, so the reply never reveals an account.
        if (!_throttle.TryRecord($"resend:{email}", 1, ResendCooldown))
            throw new TooManyRequestsException(ResendWaitMessage);
        await _access.EnsureAllowedAsync(email, ct);

        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is not null && !user.IsEmailVerified && user.DeletedAt is null)
            await SendCodeAsync(user, OtpPurpose.VerifyEmail, throwWhenThrottled: false, ct, ip);
        return new GenericAuthMessage { Message = CodeSentMessage };
    }

    public async Task<AuthSession> LoginAsync(LoginRequest request, string? ip, CancellationToken ct = default)
    {
        await ValidateAsync(_loginValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        // Lockout with exponential backoff per account and per IP; the same 429 for every email.
        if (_lockout?.RetryAfter(email, ip) is TimeSpan wait)
            throw new TooManyRequestsException(TooManyAttemptsMessage, wait);
        await _access.EnsureAllowedAsync(email, ct);

        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is null || user.DeletedAt is not null || user.PasswordHash is null)
        {
            // Spend the same time as a real check so response timing does not reveal accounts.
            _passwords.VerifyAgainstDummy(request.Password);
            _lockout?.RecordFailure(email, ip);
            throw new UnauthorizedException(InvalidLoginMessage);
        }

        var (valid, needsRehash) = _passwords.Verify(user, user.PasswordHash, request.Password);
        if (!valid)
        {
            var failures = _lockout?.RecordFailure(email, ip) ?? 0;
            await WarnOwnerAsync(user, failures, ct);
            throw new UnauthorizedException(InvalidLoginMessage);
        }

        _lockout?.RecordSuccess(email);
        if (needsRehash) user.PasswordHash = _passwords.Hash(user, request.Password);

        if (!user.IsEmailVerified)
        {
            await _repo.SaveChangesAsync(ct);
            await SendCodeAsync(user, OtpPurpose.VerifyEmail, throwWhenThrottled: false, ct, ip);
            throw new ForbiddenException("Verify your email to continue. We sent you a new code.", NotVerifiedCode);
        }

        return await CreateSessionAsync(user, null, ip, ct);
    }

    public async Task<AuthSession> RefreshAsync(string? refreshToken, string? ip, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) throw new UnauthorizedException(SessionExpiredMessage);

        var current = await _repo.FindRefreshTokenAsync(_secrets.HashToken(refreshToken), ct);
        if (current is null) throw new UnauthorizedException(SessionExpiredMessage);

        if (current.RevokedAt is not null)
        {
            if (current.ReplacedByTokenId is not null)
            {
                // A rotated token came back: assume it was stolen and end every session in the family.
                _logger.LogWarning("Refresh token reuse detected for user {UserId}; revoking family {FamilyId}", current.UserId, current.FamilyId);
                await _repo.RevokeFamilyAsync(current.FamilyId, "reuse-detected", Now, ct);
                await _repo.SaveChangesAsync(ct);
            }
            throw new UnauthorizedException(SessionExpiredMessage);
        }
        if (!current.IsActive(Now)) throw new UnauthorizedException(SessionExpiredMessage);

        var user = await _repo.FindUserByIdAsync(current.UserId, ct);
        if (user is null || user.DeletedAt is not null || !user.IsEmailVerified
            || (_access is not null && !await _access.IsAllowedAsync(user.Email, ct)))
        {
            await _repo.RevokeFamilyAsync(current.FamilyId, "user-unavailable", Now, ct);
            await _repo.SaveChangesAsync(ct);
            throw new UnauthorizedException(SessionExpiredMessage);
        }

        var session = await CreateSessionAsync(user, current.FamilyId, ip, ct, rotateFrom: current, mfaVerifiedAt: current.MfaVerifiedAt);
        return session;
    }

    public async Task LogoutAsync(string? refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) return;
        var token = await _repo.FindRefreshTokenAsync(_secrets.HashToken(refreshToken), ct);
        if (token is null) return;
        await _repo.RevokeFamilyAsync(token.FamilyId, "logout", Now, ct);
        await _repo.SaveChangesAsync(ct);
    }

    public async Task<GenericAuthMessage> ForgotPasswordAsync(ForgotPasswordRequest request, string? ip = null, CancellationToken ct = default)
    {
        await ValidateAsync(_forgotValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        var generic = new GenericAuthMessage { Message = ResetSentMessage };
        await _access.EnsureAllowedAsync(email, ct);
        // Over the limit we quietly send nothing; the reply never changes.
        if (!_throttle.TryRecord($"forgot:{email}", 5, TimeSpan.FromHours(1))) return generic;

        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is not null && user.DeletedAt is null)
            await SendCodeAsync(user, OtpPurpose.ResetPassword, throwWhenThrottled: false, ct, ip);
        return generic;
    }

    public async Task<GenericAuthMessage> ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct = default)
    {
        await ValidateAsync(_resetValidator, request, ct);
        var email = NormalizeEmail(request.Email);
        if (!_throttle.TryRecord($"reset:{email}", 10, TimeSpan.FromMinutes(10)))
            throw new TooManyRequestsException(TooManyAttemptsMessage);
        await _access.EnsureAllowedAsync(email, ct);

        var user = await _repo.FindUserByEmailAsync(email, ct);
        if (user is null || user.DeletedAt is not null) throw new ValidationException(InvalidCodeMessage);

        await ConsumeCodeAsync(user, OtpPurpose.ResetPassword, request.Code, ct);
        user.PasswordHash = _passwords.Hash(user, request.NewPassword);
        user.EmailVerifiedAt ??= Now; // reading the code proves the inbox
        await _repo.RevokeAllForUserAsync(user.Id, "password-reset", Now, ct);
        user.TokensValidAfter = Now;
        await _repo.SaveChangesAsync(ct);
        _cutoff?.Invalidate(user.Id);
        await _lifecycle.OnVerifiedAsync(user.Id, ct);
        return new GenericAuthMessage { Message = PasswordResetMessage };
    }

    public async Task<UserDto> GetMeAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(SessionExpiredMessage);
        return Dto(user);
    }

    public async Task<UserDto> UpdateProfileAsync(Guid userId, UpdateProfileRequest request, CancellationToken ct = default)
    {
        await ValidateAsync(_profileValidator, request, ct);
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(SessionExpiredMessage);

        if (request.Handle is not null)
        {
            var handle = request.Handle.Trim();
            if (await _repo.HandleTakenAsync(handle.ToLowerInvariant(), user.Id, ct)) throw new ConflictException("This handle is taken");
            user.Handle = handle;
            user.HandleNormalized = handle.ToLowerInvariant();
        }
        if (request.UserType is not null)
        {
            // The account type is chosen once, during onboarding. Afterwards it is not client-settable
            // (mass-assignment guard): only the same value is accepted, as a no-op.
            var type = ParseUserType(request.UserType);
            if (user.OnboardedAt is not null && type != user.UserType) throw new ValidationException(AccountTypeLockedMessage);
            user.UserType = type;
        }
        if (request.CompanyName is not null) user.CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim();
        if (user.UserType == UserType.Brand && string.IsNullOrWhiteSpace(user.CompanyName))
            throw new ValidationException("Company name is required for brands");
        if (request.Games is not null)
        {
            var games = request.Games.Select(g => g.Trim()).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            user.Games = games.Length == 0 ? null : string.Join(",", games);
        }
        if (request.City is not null) user.City = string.IsNullOrWhiteSpace(request.City) ? null : KultVibe.Domain.Profiles.ProfileValues.Canonical(request.City, KultVibe.Domain.Profiles.ProfileValues.Cities);
        if (request.Region is not null) user.Region = string.IsNullOrWhiteSpace(request.Region) ? null : KultVibe.Domain.Profiles.ProfileValues.Canonical(request.Region, KultVibe.Domain.Profiles.ProfileValues.Regions);
        if (request.Bio is not null) user.Bio = string.IsNullOrWhiteSpace(request.Bio) ? null : request.Bio.Trim();
        if (request.MainGame is not null) user.MainGame = string.IsNullOrWhiteSpace(request.MainGame) ? null : request.MainGame.Trim();
        if (request.Interests is not null) user.Interests = CanonicalInterests(request.Interests);
        if (request.MarketingConsent is bool consent && consent != user.MarketingConsent)
        {
            user.MarketingConsent = consent;
            user.MarketingConsentAt = Now;
        }
        if (request.CompleteOnboarding == true)
        {
            if (string.IsNullOrWhiteSpace(user.Handle)) throw new ValidationException("Handle is required");
            user.OnboardedAt ??= Now;
        }

        await _repo.SaveChangesAsync(ct);
        return Dto(user);
    }

    public async Task<UserDto> BootstrapAdminAsync(BootstrapAdminRequest request, CancellationToken ct = default)
    {
        if (await _repo.AnyAdminAsync(ct)) throw new ConflictException("An admin already exists. Use an admin account instead.");
        var user = await _repo.FindUserByEmailAsync(NormalizeEmail(request.Email ?? string.Empty), ct);
        if (user is null || !user.IsEmailVerified || user.DeletedAt is not null)
            throw new NotFoundException("No verified account uses that email");
        user.Roles.Add(new UserRole { UserId = user.Id, Role = Role.Admin, GrantedAt = Now });
        await _repo.SaveChangesAsync(ct);
        return Dto(user);
    }

    public Task<AuthSession> CreateSessionAsync(User user, Guid? familyId, string? ip, CancellationToken ct = default)
        => CreateSessionAsync(user, familyId, ip, ct, rotateFrom: null, mfaVerifiedAt: null);

    public async Task SignOutEverywhereAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(SessionExpiredMessage);
        await _repo.RevokeAllForUserAsync(user.Id, "sign-out-everywhere", Now, ct);
        user.TokensValidAfter = Now;
        await _repo.SaveChangesAsync(ct);
        _cutoff?.Invalidate(user.Id);
        _logger.LogInformation("User {UserId} signed out of every device", user.Id);
    }

    public async Task<GenericAuthMessage> ChangePasswordAsync(Guid userId, ChangePasswordRequest request, CancellationToken ct = default)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(request.CurrentPassword)) errors.Add("Current password is required");
        if (string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length < 8) errors.Add("Password must be at least 8 characters");
        else if (request.NewPassword.Length > 128) errors.Add("Password must be 128 characters or fewer");
        if (errors.Count > 0) throw new ValidationException(errors);
        if (!_throttle.TryRecord($"change-password:{userId:N}", 5, TimeSpan.FromMinutes(15))) throw new TooManyRequestsException(TooManyAttemptsMessage);

        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(SessionExpiredMessage);
        if (user.PasswordHash is null) throw new ValidationException("This account signs in with Google or Discord. Use Forgot password to add one.");
        if (!_passwords.Verify(user, user.PasswordHash, request.CurrentPassword).Valid) throw new ValidationException(WrongPasswordMessage);

        user.PasswordHash = _passwords.Hash(user, request.NewPassword);
        await _repo.RevokeAllForUserAsync(user.Id, "password-change", Now, ct);
        user.TokensValidAfter = Now;
        await _repo.SaveChangesAsync(ct);
        _cutoff?.Invalidate(user.Id);
        return new GenericAuthMessage { Message = PasswordChangedMessage };
    }

    public async Task<AuthSession> ElevateSessionAsync(Guid userId, string? refreshToken, string? ip, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken)) throw new UnauthorizedException(SessionExpiredMessage);
        var current = await _repo.FindRefreshTokenAsync(_secrets.HashToken(refreshToken), ct);
        if (current is null || current.UserId != userId || !current.IsActive(Now)) throw new UnauthorizedException(SessionExpiredMessage);
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(SessionExpiredMessage);
        return await CreateSessionAsync(user, current.FamilyId, ip, ct, rotateFrom: current, mfaVerifiedAt: Now);
    }

    private async Task<AuthSession> CreateSessionAsync(User user, Guid? familyId, string? ip, CancellationToken ct, RefreshToken? rotateFrom, DateTime? mfaVerifiedAt)
    {
        var now = Now;
        var plain = _secrets.NewToken();
        var token = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = _secrets.HashToken(plain),
            FamilyId = familyId ?? Guid.NewGuid(),
            // Admins and referees: 24 hours that rotation never extends. Everyone else: 7 days, sliding.
            ExpiresAt = user.IsPrivileged
                ? (rotateFrom is null ? now + RefreshToken.PrivilegedLifetime : Min(rotateFrom.ExpiresAt, now + RefreshToken.PrivilegedLifetime))
                : now + RefreshToken.Lifetime,
            CreatedByIp = ip,
            MfaVerifiedAt = mfaVerifiedAt,
        };
        _repo.AddRefreshToken(token);
        user.LastLoginAt = now;

        if (rotateFrom is not null)
        {
            // Mark the old token rotated in the same save; the repository's concurrency check
            // makes a second concurrent use of the same token fail instead of forking the family.
            rotateFrom.RevokedAt = now;
            rotateFrom.RevokedReason = "rotated";
            rotateFrom.ReplacedByTokenId = token.Id;
        }

        try
        {
            await _repo.SaveChangesAsync(ct);
        }
        catch (RefreshTokenConcurrencyException)
        {
            await _repo.RevokeFamilyAsync(token.FamilyId, "reuse-detected", now, ct);
            await _repo.SaveChangesAsync(ct);
            throw new UnauthorizedException(SessionExpiredMessage);
        }

        // F2: every new admin sign-in (not a refresh) is emailed to all admins, once per admin and IP per hour.
        if (rotateFrom is null && _securityAlerts is not null && user.HasRole(Role.Admin))
            await _securityAlerts.RaiseAsync(KultVibe.Application.Common.ISecurityAlerts.AdminSignIn, "New admin sign-in",
                $"Admin @{user.Handle ?? user.Id.ToString()} signed in at {now:u} from {ip ?? "an unknown address"}. If this was not them, sign out all devices and change the password.",
                $"{user.Id}:{ip}", ct);

        var (access, expires) = _tokens.Issue(user, mfaVerifiedAt);
        return new AuthSession(new AuthResponse { AccessToken = access, AccessTokenExpiresAt = expires, User = Dto(user) }, plain, token.ExpiresAt);
    }

    /// <summary>
    /// Email code cost caps (Prompt 5): per address one a minute, 5 an hour and 15 a day; per IP 20 an hour and
    /// 50 a day across all addresses. Over a cap nothing is sent and the reply does not change.
    /// </summary>
    private async Task SendCodeAsync(User user, OtpPurpose purpose, bool throwWhenThrottled, CancellationToken ct, string? ip = null)
    {
        var cooldownOk = _throttle.TryRecord($"otp-cooldown:{purpose}:{user.Email}", 1, ResendCooldown);
        var hourlyOk = cooldownOk && _throttle.TryRecord($"otp-hourly:{purpose}:{user.Email}", MaxCodesPerHour, TimeSpan.FromHours(1));
        var dailyOk = hourlyOk && _throttle.TryRecord($"otp-daily:{user.Email}", MaxEmailCodesPerDay, TimeSpan.FromDays(1));
        var ipOk = dailyOk && (ip is null || (_throttle.TryRecord($"otp-ip-hourly:{ip}", MaxEmailCodesPerIpHour, TimeSpan.FromHours(1))
                                             && _throttle.TryRecord($"otp-ip-daily:{ip}", MaxEmailCodesPerIpDay, TimeSpan.FromDays(1))));
        if (!ipOk)
        {
            if (throwWhenThrottled) throw new TooManyRequestsException(ResendWaitMessage);
            return;
        }

        var code = _secrets.NewOtp();
        await _repo.InvalidateOtpsAsync(user.Id, purpose, Now, ct);
        _repo.AddOtp(new OtpCode
        {
            UserId = user.Id,
            Purpose = purpose,
            CodeHash = _secrets.HashOtp(code, user.Id, purpose),
            ExpiresAt = Now + OtpCode.Lifetime,
        });
        await _repo.SaveChangesAsync(ct);

        try
        {
            await _email.SendOtpAsync(user.Email, user.Handle, code, purpose, ct);
        }
        catch (Exception ex)
        {
            // The user can ask for another code; never fail the request or leak provider errors.
            _logger.LogError(ex, "Failed to send {Purpose} code to user {UserId}", purpose, user.Id);
        }
    }

    private async Task ConsumeCodeAsync(User user, OtpPurpose purpose, string code, CancellationToken ct)
    {
        var otp = await _repo.FindLatestOtpAsync(user.Id, purpose, ct);
        if (otp is null || !otp.IsUsable(Now)) throw new ValidationException(InvalidCodeMessage);

        otp.Attempts++;
        if (!_secrets.FixedTimeEquals(otp.CodeHash, _secrets.HashOtp(code.Trim(), user.Id, purpose)))
        {
            await _repo.SaveChangesAsync(ct);
            throw new ValidationException(InvalidCodeMessage);
        }
        otp.ConsumedAt = Now;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>After 10 wrong passwords in a row (and every 10 after), tell the owner, at most once an hour.</summary>
    private async Task WarnOwnerAsync(User user, int failures, CancellationToken ct)
    {
        if (_ownerAlerts is null || failures < 10 || failures % 10 != 0) return;
        if (!_throttle.TryRecord($"login-warning:{user.Id:N}", 1, TimeSpan.FromHours(1))) return;
        try
        {
            await _ownerAlerts.SendAsync(user.Email, user.Handle, "Someone is trying to sign in to your KultVibe account", "Failed sign-in attempts",
                $"There were {failures} wrong-password attempts on your account. Sign-in is paused for a while after repeated failures. " +
                "If this wasn't you, nothing has been accessed, but choose a new password using Forgot password, and never share it.", "/forgot-password", ct);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not send the failed sign-in warning to user {UserId}", user.Id); }
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    private static UserType ParseUserType(string value) => Enum.Parse<UserType>(value.Trim(), ignoreCase: true);

    private static string? CanonicalInterests(IEnumerable<string> values)
    {
        var canonical = values
            .Select(v => WaitlistInterests.AllowedValues.First(a => string.Equals(a, v.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return canonical.Length == 0 ? null : string.Join(",", canonical);
    }

    private static string[] Split(string? csv)
        => csv?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();

    public static UserDto ToDto(User user, string? phone = null) => new()
    {
        Id = user.Id,
        Email = user.Email,
        Handle = user.Handle,
        UserType = user.UserType.ToString(),
        CompanyName = user.CompanyName,
        Roles = user.Roles.Select(r => r.Role.ToString()).OrderBy(r => r).ToArray(),
        Interests = Split(user.Interests),
        Games = Split(user.Games),
        City = user.City,
        EmailVerified = user.IsEmailVerified,
        Onboarded = user.OnboardedAt.HasValue,
        CreatedAt = user.CreatedAt,
        Bio = user.Bio,
        AvatarUrl = user.AvatarUrl,
        Region = user.Region,
        MainGame = user.MainGame,
        PhoneMasked = user.PhoneVerifiedAt is null ? null : PhoneNumbers.Mask(phone ?? user.Phone),
        PhoneVerified = user.PhoneVerifiedAt is not null,
        IsFoundingMember = user.IsFoundingMember,
        FoundingNumber = user.FoundingNumber,
        ReferralCode = user.ReferralCode,
        MarketingConsent = user.MarketingConsent,
        TermsVersion = user.TermsVersion,
        MfaRequired = user.IsPrivileged,
    };

    private static async Task ValidateAsync<T>(IValidator<T> validator, T request, CancellationToken ct)
    {
        var result = await validator.ValidateAsync(request, ct);
        if (!result.IsValid) throw new ValidationException(result.Errors.Select(e => e.ErrorMessage).ToList());
    }
}

/// <summary>Thrown by the repository when a refresh token was rotated concurrently by another request.</summary>
public sealed class RefreshTokenConcurrencyException : Exception
{
    public RefreshTokenConcurrencyException() : base("Refresh token was already rotated") { }
}
