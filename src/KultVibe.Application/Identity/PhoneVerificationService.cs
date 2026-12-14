using KultVibe.Application.Admin;
using KultVibe.Application.Common;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Application.Identity;

/// <summary>Nigerian mobile numbers in Termii's format: 234 followed by ten digits, no plus.</summary>
public static class PhoneNumbers
{
    /// <summary>
    /// Mobile ranges only (070x, 080x, 081x, 090x, 091x). 0700, 0800 and 0900 (premium, toll-free and
    /// non-geographic service numbers) and every non-Nigerian number are refused.
    /// </summary>
    private static readonly string[] MobilePrefixes = { "70", "80", "81", "90", "91" };

    /// <summary>Accepts +234..., 234..., 0... or the bare ten digits; returns 234XXXXXXXXXX or null.</summary>
    public static string? Normalise(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var trimmed = input.Trim();
        // An explicit international prefix must be Nigeria's.
        if ((trimmed.StartsWith('+') || trimmed.StartsWith("00")) && !trimmed.TrimStart('+', '0').StartsWith("234")) return null;
        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00234")) digits = digits[5..];
        else if (digits.StartsWith("234")) digits = digits[3..];
        else if (digits.StartsWith("0")) digits = digits[1..];
        if (digits.Length != 10 || !MobilePrefixes.Contains(digits[..2])
            || (digits[2] == '0' && digits[..2] is "70" or "80" or "90")) return null;
        return "234" + digits;
    }

    /// <summary>For logs and screens: the last three digits are hidden.</summary>
    public static string Mask(string? phone)
        => string.IsNullOrEmpty(phone) ? string.Empty : phone.Length <= 3 ? "***" : phone[..^3] + "***";
}

public sealed class StartPhoneVerificationRequest
{
    public string Phone { get; init; } = string.Empty;
}

public sealed class ConfirmPhoneRequest
{
    public string Code { get; init; } = string.Empty;
}

public interface IPhoneVerificationService
{
    bool Enabled { get; }
    Task<GenericAuthMessage> StartAsync(Guid userId, StartPhoneVerificationRequest request, string? ip = null, CancellationToken ct = default);
    Task<UserDto> ConfirmAsync(Guid userId, ConfirmPhoneRequest request, CancellationToken ct = default);
}

/// <summary>
/// Phone OTP with the same rules as email codes: keyed hash only, 10 minutes, 5 guesses, one send per
/// minute and five per hour per number (and per account); the API also limits per IP.
/// Off until Features:PhoneVerification is true.
/// </summary>
public sealed class PhoneVerificationService : IPhoneVerificationService
{
    public const string CodeSentMessage = "We sent a 6-digit code by SMS. It expires in 10 minutes.";
    public const string DisabledMessage = "Phone verification is not available yet.";

    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);
    private readonly IIdentityRepository _repo;
    private readonly ISecretGenerator _secrets;
    private readonly IAttemptThrottle _throttle;
    private readonly ISmsSender _sms;
    private readonly IAccountLifecycle _lifecycle;
    private readonly AccountFeatures _features;
    private readonly TimeProvider _time;
    private readonly ILogger<PhoneVerificationService> _logger;
    private readonly ISmsBudget? _budget;
    private readonly IFieldProtector? _fields;

    public PhoneVerificationService(IIdentityRepository repo, ISecretGenerator secrets, IAttemptThrottle throttle, ISmsSender sms,
        IAccountLifecycle lifecycle, IOptions<AccountFeatures> features, TimeProvider time, ILogger<PhoneVerificationService> logger, ISmsBudget? budget = null,
        IFieldProtector? fields = null)
    {
        _budget = budget; _fields = fields;
        _repo = repo; _secrets = secrets; _throttle = throttle; _sms = sms; _lifecycle = lifecycle;
        _features = features.Value; _time = time; _logger = logger;
    }

    public bool Enabled => _features.PhoneVerification;
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public const string SmsPausedMessage = "SMS codes are paused for now. Please try again later.";

    public async Task<GenericAuthMessage> StartAsync(Guid userId, StartPhoneVerificationRequest request, string? ip = null, CancellationToken ct = default)
    {
        if (!Enabled) throw new NotFoundException(DisabledMessage);
        var phone = PhoneNumbers.Normalise(request.Phone) ?? throw new ValidationException("Enter a valid Nigerian mobile number");
        var user = await LoadAsync(userId, ct);
        if (_fields.PhoneOf(user) == phone && user.PhoneVerifiedAt is not null) throw new ConflictException("This number is already verified on your account");
        if (await _repo.PhoneTakenAsync(phone, _fields?.PhoneIndex(phone) ?? phone, user.Id, ct)) throw new ConflictException("This number is already in use");

        // Cost caps (Prompt 5): per number, per account and per IP, hourly and daily.
        var ok = _throttle.TryRecord($"phone-cooldown:{phone}", 1, Cooldown)
                 && _throttle.TryRecord($"phone-hourly:{phone}", 5, TimeSpan.FromHours(1))
                 && _throttle.TryRecord($"phone-daily:{phone}", 10, TimeSpan.FromDays(1))
                 && _throttle.TryRecord($"phone-user-hourly:{user.Id}", 5, TimeSpan.FromHours(1))
                 && _throttle.TryRecord($"phone-user-daily:{user.Id}", 10, TimeSpan.FromDays(1))
                 && (ip is null || (_throttle.TryRecord($"phone-ip-hourly:{ip}", 5, TimeSpan.FromHours(1))
                                    && _throttle.TryRecord($"phone-ip-daily:{ip}", 10, TimeSpan.FromDays(1))));
        if (!ok) throw new TooManyRequestsException(AuthService.ResendWaitMessage);
        // The platform-wide daily SMS cap (Admin → Security). Reaching it pauses SMS and alerts admins.
        if (_budget is not null && !await _budget.TryUseAsync(ct)) throw new TooManyRequestsException(SmsPausedMessage, TimeSpan.FromHours(1));

        var code = _secrets.NewOtp();
        await _repo.InvalidateOtpsAsync(user.Id, OtpPurpose.VerifyPhone, Now, ct);
        var otp = new OtpCode
        {
            UserId = user.Id,
            Purpose = OtpPurpose.VerifyPhone,
            CodeHash = _secrets.HashOtp(code, user.Id, OtpPurpose.VerifyPhone),
            ExpiresAt = Now + OtpCode.Lifetime,
            // Encrypted at rest (E1); the plain column is only written when no protector is configured (unit tests).
            Destination = _fields is null ? phone : null,
            DestinationEncrypted = _fields?.Protect(ProtectedFields.Phone, phone),
        };
        _repo.AddOtp(otp);
        await _repo.SaveChangesAsync(ct);

        try
        {
            var result = await _sms.SendAsync(phone, $"Your KultVibe code is {code}. It expires in 10 minutes. Never share it.", ct);
            otp.ProviderMessageId = result.MessageId;
            otp.DeliveryStatus = result.Accepted ? "Sent" : "Failed";
            otp.DeliveryUpdatedAt = Now;
            await _repo.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // Never the code or the full number in logs.
            _logger.LogError(ex, "SMS code send failed for {Phone}", PhoneNumbers.Mask(phone));
        }
        return new GenericAuthMessage { Message = CodeSentMessage };
    }

    public async Task<UserDto> ConfirmAsync(Guid userId, ConfirmPhoneRequest request, CancellationToken ct = default)
    {
        if (!Enabled) throw new NotFoundException(DisabledMessage);
        if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Trim().Length != 6 || !request.Code.Trim().All(char.IsDigit))
            throw new ValidationException("Code must be 6 digits");
        var user = await LoadAsync(userId, ct);
        if (!_throttle.TryRecord($"phone-verify:{user.Id}", 10, TimeSpan.FromMinutes(10)))
            throw new TooManyRequestsException(AuthService.TooManyAttemptsMessage);

        var otp = await _repo.FindLatestOtpAsync(user.Id, OtpPurpose.VerifyPhone, ct);
        var destination = _fields?.Unprotect(ProtectedFields.Phone, otp?.DestinationEncrypted) ?? otp?.Destination;
        if (otp is null || !otp.IsUsable(Now) || destination is null) throw new ValidationException(AuthService.InvalidCodeMessage);
        otp.Attempts++;
        if (!_secrets.FixedTimeEquals(otp.CodeHash, _secrets.HashOtp(request.Code.Trim(), user.Id, OtpPurpose.VerifyPhone)))
        {
            await _repo.SaveChangesAsync(ct);
            throw new ValidationException(AuthService.InvalidCodeMessage);
        }
        otp.ConsumedAt = Now;
        if (_fields is null) user.Phone = destination; else _fields.SetPhone(user, destination);
        user.PhoneVerifiedAt = Now;
        await _repo.SaveChangesAsync(ct);
        await _lifecycle.OnVerifiedAsync(user.Id, ct);
        return AuthService.ToDto(user, destination);
    }

    private async Task<User> LoadAsync(Guid userId, CancellationToken ct)
    {
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        return user;
    }
}
