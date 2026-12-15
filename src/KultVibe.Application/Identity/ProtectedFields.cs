using KultVibe.Domain.Identity;

namespace KultVibe.Application.Identity;

/// <summary>
/// Personal identifiers encrypted at rest (Prompt 5, E1): phone numbers and OAuth provider ids (later bank
/// and KYC references). The value is stored encrypted with Data Protection; equality lookups use a keyed
/// HMAC "blind index" so the database never holds the plain value. Rows written before Prompt 5 still have
/// the plain column; they are read as a fallback and re-encrypted by the start-up backfill.
/// </summary>
public static class ProtectedFields
{
    public const string Phone = "phone";
    public const string OAuthId = "oauth-id";

    public static void SetPhone(this IFieldProtector fields, User user, string? phone234)
    {
        user.Phone = null;
        user.PhoneEncrypted = phone234 is null ? null : fields.Protect(Phone, phone234);
        user.PhoneHash = phone234 is null ? null : fields.BlindIndex(Phone, phone234);
    }

    /// <summary>The user's phone in plain text, or null.</summary>
    public static string? PhoneOf(this IFieldProtector? fields, User user)
        => fields?.Unprotect(Phone, user.PhoneEncrypted) ?? user.Phone;

    public static string PhoneIndex(this IFieldProtector fields, string phone234) => fields.BlindIndex(Phone, phone234);

    /// <summary>Lookup key stored in ExternalLogins.ProviderUserId instead of the provider's raw id.</summary>
    public static string OAuthKey(this IFieldProtector fields, ExternalProvider provider, string providerUserId)
        => fields.BlindIndex(OAuthId, $"{provider}:{providerUserId}");
}
