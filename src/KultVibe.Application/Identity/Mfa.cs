using System.Security.Cryptography;
using System.Text;
using KultVibe.Domain.Exceptions;
using KultVibe.Domain.Identity;
using Microsoft.Extensions.Logging;

namespace KultVibe.Application.Identity;

/// <summary>RFC 4648 base32 (no padding), the format authenticator apps expect for TOTP secrets.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] Decode(string text)
    {
        var clean = text.Replace(" ", string.Empty).Replace("-", string.Empty).TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean)
        {
            var v = Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException("Not base32");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { output.Add((byte)((buffer >> (bits - 8)) & 0xFF)); bits -= 8; }
        }
        return output.ToArray();
    }
}

/// <summary>TOTP (RFC 6238): HMAC-SHA1, 6 digits, 30-second steps — what every authenticator app uses.</summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        var hash = HMACSHA1.HashData(secret, counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    /// <summary>
    /// The step whose code matches, allowing one step of clock drift either way, and only steps after
    /// <paramref name="lastUsedStep"/> so a code is never accepted twice. Null when nothing matches.
    /// </summary>
    public static long? Match(byte[] secret, string code, DateTimeOffset now, long lastUsedStep)
    {
        code = (code ?? string.Empty).Replace(" ", string.Empty);
        if (code.Length != Digits || !code.All(char.IsAsciiDigit)) return null;
        var current = StepAt(now);
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (step <= lastUsedStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(code))) return step;
        }
        return null;
    }
}

public sealed class MfaStatusDto
{
    /// <summary>True for admins and referees: their admin/referee endpoints need a recent MFA check.</summary>
    public bool Required { get; init; }
    public bool Enabled { get; init; }
    public int RecoveryCodesLeft { get; init; }
    /// <summary>When this session's MFA check stops counting (12 hours after it), or null.</summary>
    public DateTime? VerifiedUntil { get; init; }
}

public sealed class MfaEnrolmentDto
{
    /// <summary>Base32 secret, grouped in fours for typing into an app by hand.</summary>
    public string Secret { get; init; } = string.Empty;
    public string OtpauthUri { get; init; } = string.Empty;
    /// <summary>The otpauth URI as an SVG QR code.</summary>
    public string QrSvg { get; init; } = string.Empty;
}

public sealed class MfaCodeRequest
{
    /// <summary>The 6-digit code from the authenticator app, or one recovery code.</summary>
    public string Code { get; init; } = string.Empty;
}

/// <summary>Sign-in result plus, after enrolment or regeneration only, the recovery codes (shown once).</summary>
public sealed class MfaSessionResponse
{
    public AuthResponse Session { get; init; } = new();
    public string[] RecoveryCodes { get; init; } = Array.Empty<string>();
}

public sealed record MfaSession(AuthSession Session, string[] RecoveryCodes);

/// <summary>Renders an otpauth URI as an SVG QR code (implemented in the API layer).</summary>
public interface IQrCodeRenderer
{
    string Svg(string text);
}

public interface IMfaService
{
    Task<MfaStatusDto> StatusAsync(Guid userId, DateTime? sessionMfaAt, CancellationToken ct = default);
    Task<MfaEnrolmentDto> BeginEnrolmentAsync(Guid userId, CancellationToken ct = default);
    Task<MfaSession> ConfirmEnrolmentAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default);
    Task<MfaSession> VerifyAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default);
    Task<MfaSession> RegenerateRecoveryCodesAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default);
}

/// <summary>
/// TOTP MFA for admins and referees (Prompt 5). The secret is encrypted with Data Protection; the ten
/// recovery codes are stored as keyed hashes and work once each. A successful check stamps the
/// refresh-token family, so the access tokens it mints carry "mfa_at" for the next 12 hours.
/// </summary>
public sealed class MfaService : IMfaService
{
    public const int RecoveryCodeCount = 10;
    public static readonly TimeSpan Freshness = TimeSpan.FromHours(12);
    public const string InvalidCodeMessage = "That code is not valid. Use the current code from your app, or a recovery code.";
    public const string AlreadyEnabledMessage = "MFA is already set up on this account.";
    public const string NotEnabledMessage = "Set up MFA first.";
    private const string SecretPurpose = "mfa-secret";
    private const string RecoveryScope = "mfa-recovery";
    private const string RecoveryAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    private readonly IIdentityRepository _repo;
    private readonly IFieldProtector _protector;
    private readonly ISecretGenerator _secrets;
    private readonly IAttemptThrottle _throttle;
    private readonly IAuthService _auth;
    private readonly IQrCodeRenderer _qr;
    private readonly TimeProvider _time;
    private readonly ILogger<MfaService> _logger;

    public MfaService(IIdentityRepository repo, IFieldProtector protector, ISecretGenerator secrets, IAttemptThrottle throttle,
        IAuthService auth, IQrCodeRenderer qr, TimeProvider time, ILogger<MfaService> logger)
    {
        _repo = repo; _protector = protector; _secrets = secrets; _throttle = throttle; _auth = auth; _qr = qr; _time = time; _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<MfaStatusDto> StatusAsync(Guid userId, DateTime? sessionMfaAt, CancellationToken ct = default)
    {
        var user = await LoadAsync(userId, ct);
        var mfa = await _repo.FindMfaAsync(userId, ct);
        var fresh = sessionMfaAt is DateTime at && Now - at <= Freshness ? at + Freshness : (DateTime?)null;
        return new MfaStatusDto
        {
            Required = user.IsPrivileged,
            Enabled = mfa?.IsEnabled ?? false,
            RecoveryCodesLeft = mfa?.IsEnabled == true ? await _repo.CountUnusedRecoveryCodesAsync(userId, ct) : 0,
            VerifiedUntil = fresh,
        };
    }

    public async Task<MfaEnrolmentDto> BeginEnrolmentAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await LoadAsync(userId, ct);
        var mfa = await _repo.FindMfaAsync(userId, ct);
        if (mfa?.IsEnabled == true) throw new ConflictException(AlreadyEnabledMessage);
        if (mfa is null) { mfa = new UserMfa { UserId = userId, CreatedAt = Now }; _repo.AddMfa(mfa); }

        var secret = Base32.Encode(RandomNumberGenerator.GetBytes(20));
        mfa.PendingSecretEncrypted = _protector.Protect(SecretPurpose, secret);
        mfa.PendingCreatedAt = Now;
        mfa.UpdatedAt = Now;
        await _repo.SaveChangesAsync(ct);

        var label = Uri.EscapeDataString($"KultVibe:{user.Email}");
        var uri = $"otpauth://totp/{label}?secret={secret}&issuer=KultVibe&algorithm=SHA1&digits={Totp.Digits}&period={Totp.StepSeconds}";
        return new MfaEnrolmentDto { Secret = string.Join(' ', secret.Chunk(4).Select(c => new string(c))), OtpauthUri = uri, QrSvg = _qr.Svg(uri) };
    }

    public async Task<MfaSession> ConfirmEnrolmentAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default)
    {
        Throttle(userId);
        await LoadAsync(userId, ct);
        var mfa = await _repo.FindMfaAsync(userId, ct);
        if (mfa?.IsEnabled == true) throw new ConflictException(AlreadyEnabledMessage);
        var pending = mfa is null ? null : _protector.Unprotect(SecretPurpose, mfa.PendingSecretEncrypted);
        if (mfa is null || pending is null || mfa.PendingCreatedAt is null || Now - mfa.PendingCreatedAt > TimeSpan.FromMinutes(30))
            throw new ValidationException("Start MFA set-up again: the QR code expired.");

        var step = Totp.Match(Base32.Decode(pending), request.Code, _time.GetUtcNow(), 0) ?? throw new ValidationException(InvalidCodeMessage);
        mfa.SecretEncrypted = mfa.PendingSecretEncrypted;
        mfa.PendingSecretEncrypted = null;
        mfa.PendingCreatedAt = null;
        mfa.EnabledAt = Now;
        mfa.LastUsedStep = step;
        mfa.UpdatedAt = Now;
        var codes = await ReplaceRecoveryCodesAsync(userId, ct);
        await _repo.SaveChangesAsync(ct);
        _logger.LogInformation("MFA enabled for user {UserId}", userId);
        _throttle.Reset(ThrottleKey(userId));
        return new MfaSession(await _auth.ElevateSessionAsync(userId, refreshToken, ip, ct), codes);
    }

    public async Task<MfaSession> VerifyAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default)
    {
        await CheckCodeAsync(userId, request, ct);
        return new MfaSession(await _auth.ElevateSessionAsync(userId, refreshToken, ip, ct), Array.Empty<string>());
    }

    public async Task<MfaSession> RegenerateRecoveryCodesAsync(Guid userId, MfaCodeRequest request, string? refreshToken, string? ip, CancellationToken ct = default)
    {
        await CheckCodeAsync(userId, request, ct);
        var codes = await ReplaceRecoveryCodesAsync(userId, ct);
        await _repo.SaveChangesAsync(ct);
        return new MfaSession(await _auth.ElevateSessionAsync(userId, refreshToken, ip, ct), codes);
    }

    private async Task CheckCodeAsync(Guid userId, MfaCodeRequest request, CancellationToken ct)
    {
        Throttle(userId);
        await LoadAsync(userId, ct);
        var mfa = await _repo.FindMfaAsync(userId, ct);
        var secret = mfa?.IsEnabled == true ? _protector.Unprotect(SecretPurpose, mfa.SecretEncrypted) : null;
        if (mfa is null || secret is null) throw new ValidationException(NotEnabledMessage);

        var code = (request.Code ?? string.Empty).Trim();
        if (code.Length > 40) throw new ValidationException(InvalidCodeMessage);
        var step = Totp.Match(Base32.Decode(secret), code, _time.GetUtcNow(), mfa.LastUsedStep);
        if (step is long s)
        {
            mfa.LastUsedStep = s;
            mfa.UpdatedAt = Now;
        }
        else
        {
            var hash = _secrets.HashKeyed(RecoveryScope + ":" + userId.ToString("N"), NormaliseRecovery(code));
            var recovery = await _repo.FindUnusedRecoveryCodeAsync(userId, hash, ct) ?? throw new ValidationException(InvalidCodeMessage);
            recovery.UsedAt = Now;
            _logger.LogWarning("MFA recovery code used for user {UserId}", userId);
        }
        await _repo.SaveChangesAsync(ct);
        _throttle.Reset(ThrottleKey(userId));
    }

    private async Task<string[]> ReplaceRecoveryCodesAsync(Guid userId, CancellationToken ct)
    {
        await _repo.DeleteRecoveryCodesAsync(userId, ct);
        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => NewRecoveryCode()).ToArray();
        foreach (var code in codes)
            _repo.AddRecoveryCode(new MfaRecoveryCode { UserId = userId, CodeHash = _secrets.HashKeyed(RecoveryScope + ":" + userId.ToString("N"), NormaliseRecovery(code)), CreatedAt = Now });
        return codes;
    }

    private static string NewRecoveryCode()
    {
        var chars = Enumerable.Range(0, 10).Select(_ => RecoveryAlphabet[RandomNumberGenerator.GetInt32(RecoveryAlphabet.Length)]).ToArray();
        return new string(chars, 0, 5) + "-" + new string(chars, 5, 5);
    }

    private static string NormaliseRecovery(string code) => new string(code.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string ThrottleKey(Guid userId) => $"mfa:{userId:N}";

    private void Throttle(Guid userId)
    {
        if (!_throttle.TryRecord(ThrottleKey(userId), 5, TimeSpan.FromMinutes(15)))
            throw new TooManyRequestsException(AuthService.TooManyAttemptsMessage);
    }

    private async Task<User> LoadAsync(Guid userId, CancellationToken ct)
    {
        var user = await _repo.FindUserByIdAsync(userId, ct);
        if (user is null || user.DeletedAt is not null) throw new UnauthorizedException(AuthService.SessionExpiredMessage);
        return user;
    }
}
