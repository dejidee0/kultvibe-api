using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Identity;

/// <summary>
/// Bound from "DataProtection" and "Encryption" (Prompt 5, E1). See docs/SECURITY.md for where the keys live,
/// how they are backed up and how to rotate them.
/// </summary>
public sealed class FieldEncryptionOptions
{
    /// <summary>Folder for the Data Protection key ring. Default: App_Data/keys under the content root (IIS never serves App_Data).</summary>
    public string? KeysPath { get; set; }
    /// <summary>Base64, 32 bytes. Encrypts the key ring files at rest (AES-256-GCM). Required in Production.</summary>
    public string? MasterKey { get; set; }
    /// <summary>Base64, 32 bytes or more. HMAC key for blind indexes (phone and OAuth lookups). Required in Production; never rotate without re-indexing.</summary>
    public string? IndexKey { get; set; }
}

public static class DataProtectionSetup
{
    public const string ApplicationName = "KultVibe";

    public static IServiceCollection AddFieldEncryption(this IServiceCollection services, IConfiguration configuration, string contentRoot, bool isProduction)
    {
        var options = new FieldEncryptionOptions
        {
            KeysPath = configuration["DataProtection:KeysPath"],
            MasterKey = configuration["DataProtection:MasterKey"],
            IndexKey = configuration["Encryption:IndexKey"],
        };
        var keysPath = string.IsNullOrWhiteSpace(options.KeysPath) ? Path.Combine(contentRoot, "App_Data", "keys") : options.KeysPath;
        var master = Decode(options.MasterKey, "DataProtection:MasterKey", exactly: 32);
        if (master is null && isProduction)
            throw new InvalidOperationException("DataProtection:MasterKey is not set. Production needs a 32-byte base64 key to protect the key ring (see docs/SECURITY.md).");
        var index = Decode(options.IndexKey, "Encryption:IndexKey", exactly: null);
        if (index is null && isProduction)
            throw new InvalidOperationException("Encryption:IndexKey is not set. Production needs a base64 key of at least 32 bytes (see docs/SECURITY.md).");

        Directory.CreateDirectory(keysPath);
        var builder = services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
            .SetDefaultKeyLifetime(TimeSpan.FromDays(90));
        if (master is not null)
        {
            services.AddSingleton(new KeyRingMasterKey(master));
            services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp =>
                new ConfigureOptions<KeyManagementOptions>(o => o.XmlEncryptor = new AesGcmXmlEncryptor(sp.GetRequiredService<KeyRingMasterKey>())));
        }
        services.AddSingleton(sp => new BlindIndexKey(index ?? DevelopmentIndexKey(sp.GetRequiredService<JwtKeyMaterial>())));
        return services;
    }

    private static byte[]? Decode(string? base64, string name, int? exactly)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64.Trim()); }
        catch (FormatException) { throw new InvalidOperationException($"{name} must be base64."); }
        if (exactly is { } n ? bytes.Length != n : bytes.Length < 32) throw new InvalidOperationException($"{name} must be {(exactly is null ? "at least 32" : exactly.ToString())} bytes.");
        return bytes;
    }

    /// <summary>Development and tests only: derived from the JWT secret material so nothing extra needs configuring.</summary>
    private static byte[] DevelopmentIndexKey(JwtKeyMaterial jwt)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, jwt.OtpHmacKey, 32, info: Encoding.UTF8.GetBytes("kultvibe-blind-index-dev"));
}

public sealed record KeyRingMasterKey(byte[] Key);
public sealed record BlindIndexKey(byte[] Key);

/// <summary>Encrypts each Data Protection key file with AES-256-GCM under DataProtection:MasterKey.</summary>
public sealed class AesGcmXmlEncryptor : IXmlEncryptor
{
    private readonly KeyRingMasterKey _master;
    public AesGcmXmlEncryptor(KeyRingMasterKey master) => _master = master;

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plain = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using (var aes = new AesGcm(_master.Key, tag.Length)) aes.Encrypt(nonce, plain, cipher, tag);
        CryptographicOperations.ZeroMemory(plain);
        var element = new XElement("aesGcmEncrypted",
            new XAttribute("version", "1"),
            new XElement("nonce", Convert.ToBase64String(nonce)),
            new XElement("tag", Convert.ToBase64String(tag)),
            new XElement("value", Convert.ToBase64String(cipher)));
        return new EncryptedXmlInfo(element, typeof(AesGcmXmlDecryptor));
    }
}

/// <summary>Created by Data Protection through the service provider when the key ring is read.</summary>
public sealed class AesGcmXmlDecryptor : IXmlDecryptor
{
    private readonly KeyRingMasterKey _master;

    public AesGcmXmlDecryptor(IServiceProvider services)
        => _master = services.GetService<KeyRingMasterKey>() ?? throw new InvalidOperationException("The key ring is encrypted but DataProtection:MasterKey is not set.");

    public XElement Decrypt(XElement encryptedElement)
    {
        var nonce = Convert.FromBase64String((string)encryptedElement.Element("nonce")!);
        var tag = Convert.FromBase64String((string)encryptedElement.Element("tag")!);
        var cipher = Convert.FromBase64String((string)encryptedElement.Element("value")!);
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(_master.Key, tag.Length)) aes.Decrypt(nonce, cipher, tag, plain);
        try { return XElement.Parse(Encoding.UTF8.GetString(plain)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

/// <summary>
/// One pass at start-up: rows written before field encryption get their phone, OTP destination and OAuth id
/// encrypted and indexed, and the plain value cleared. Idempotent; does nothing once everything is encrypted.
/// </summary>
public static class FieldEncryptionBackfill
{
    public static async Task<int> RunAsync(ApplicationDbContext db, IFieldProtector fields, ILogger logger, CancellationToken ct = default)
    {
        var changed = 0;
        foreach (var user in await db.Users.Where(u => u.Phone != null).ToListAsync(ct))
        {
            fields.SetPhone(user, user.Phone);
            changed++;
        }
        foreach (var otp in await db.OtpCodes.Where(o => o.Destination != null).ToListAsync(ct))
        {
            otp.DestinationEncrypted = fields.Protect(ProtectedFields.Phone, otp.Destination!);
            otp.Destination = null;
            changed++;
        }
        foreach (var login in await db.ExternalLogins.Where(e => e.ProviderUserIdEncrypted == null).ToListAsync(ct))
        {
            login.ProviderUserIdEncrypted = fields.Protect(ProtectedFields.OAuthId, login.ProviderUserId);
            login.ProviderUserId = fields.OAuthKey(login.Provider, login.ProviderUserId);
            changed++;
        }
        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Field encryption backfill: {Count} rows encrypted", changed);
        }
        return changed;
    }
}
