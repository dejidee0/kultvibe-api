using System.Security.Cryptography;

namespace KultVibe.Domain.Profiles;

/// <summary>Referral codes and acquisition-source tags.</summary>
public static class ReferralCodes
{
    // No 0/O or 1/I/L, so codes survive being read out loud or retyped.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    public const int Length = 8;

    public static string Generate()
    {
        Span<char> chars = stackalloc char[Length];
        for (var i = 0; i < Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    public static string Normalise(string code) => code.Trim().ToUpperInvariant();

    public const string Direct = "direct";
    public const string Referral = "referral";

    /// <summary>
    /// Channel for a signup: "referral" when ?ref= is a member's code; otherwise an explicit source, or the
    /// ?ref= tag itself (for example "instagram"), cleaned to lower-case letters, digits, dash and underscore.
    /// </summary>
    public static string DeriveSource(string? explicitSource, string? referral, bool referralIsMemberCode)
    {
        if (referralIsMemberCode) return Referral;
        return Clean(explicitSource) ?? Clean(referral) ?? Direct;
    }

    public static string? Clean(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var cleaned = new string(tag.Trim().ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (cleaned.Length == 0) return null;
        return cleaned.Length > 50 ? cleaned[..50] : cleaned;
    }
}
