using System.Net;
using System.Net.Http.Json;
using System.Web;
using KultVibe.Api.Tests.Infrastructure;
using KultVibe.Api.Tests.Integration;
using KultVibe.Application.Identity;
using KultVibe.Domain.Identity;
using KultVibe.Infrastructure.Identity;
using KultVibe.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KultVibe.Api.Tests.Security;

/// <summary>E1: phone numbers and OAuth ids are encrypted at rest and found by blind index.</summary>
public class FieldEncryptionTests
{
    private static string NewPhone() => "23490" + Random.Shared.Next(10000000, 99999999);

    [Fact]
    public async Task Verified_phones_are_stored_encrypted_and_still_unique()
    {
        using var f = new PhoneAndWebhookTests.PhoneFactory();
        var p = await f.CreatePlayerAsync();
        var phone = NewPhone();
        await f.Send(HttpMethod.Post, "/api/users/me/phone", p.Token, new { phone }).DataAsync<GenericAuthMessage>(HttpStatusCode.Accepted);
        var me = await f.Send(HttpMethod.Post, "/api/users/me/phone/verify", p.Token, new { code = f.Sms.Latest(phone)!.Value.Code }).DataAsync<UserDto>();
        Assert.Equal(phone[..^3] + "***", me.PhoneMasked);

        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.Users.AsNoTracking().SingleAsync(u => u.Id == p.Id);
            Assert.Null(row.Phone);
            Assert.NotNull(row.PhoneEncrypted);
            Assert.DoesNotContain(phone, row.PhoneEncrypted);
            Assert.Matches("^[0-9A-F]{64}$", row.PhoneHash!);
            Assert.All(await db.OtpCodes.AsNoTracking().Where(o => o.UserId == p.Id).ToListAsync(), o =>
            {
                Assert.Null(o.Destination);
                Assert.DoesNotContain(phone, o.DestinationEncrypted ?? string.Empty);
            });
            var fields = scope.ServiceProvider.GetRequiredService<IFieldProtector>();
            Assert.Equal(phone, fields.PhoneOf(row));
        }

        var q = await f.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Send(HttpMethod.Post, "/api/users/me/phone", q.Token, new { phone })).StatusCode);
        // The data export and the admin CSV decrypt it for the people allowed to see it.
        var export = await f.Send(HttpMethod.Get, "/api/users/me/export", p.Token);
        Assert.Contains(phone, await export.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rows_from_before_encryption_are_backfilled_and_still_match()
    {
        using var f = new PhoneAndWebhookTests.PhoneFactory();
        var p = await f.CreatePlayerAsync();
        var phone = NewPhone();
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == p.Id);
            user.Phone = phone; user.PhoneVerifiedAt = DateTime.UtcNow;
            db.ExternalLogins.Add(new ExternalLogin { UserId = p.Id, Provider = ExternalProvider.Google, ProviderUserId = "legacy-google-id", Email = p.Email });
            await db.SaveChangesAsync();

            // Legacy plaintext still blocks reuse before the backfill runs.
            var q = await f.CreatePlayerAsync();
            Assert.Equal(HttpStatusCode.Conflict, (await f.Send(HttpMethod.Post, "/api/users/me/phone", q.Token, new { phone })).StatusCode);

            var fields = scope.ServiceProvider.GetRequiredService<IFieldProtector>();
            Assert.Equal(2, await FieldEncryptionBackfill.RunAsync(db, fields, NullLogger.Instance));
            Assert.Equal(0, await FieldEncryptionBackfill.RunAsync(db, fields, NullLogger.Instance));

            var row = await db.Users.AsNoTracking().SingleAsync(u => u.Id == p.Id);
            Assert.Null(row.Phone);
            Assert.Equal(phone, fields.PhoneOf(row));
            var login = await db.ExternalLogins.AsNoTracking().SingleAsync(e => e.UserId == p.Id);
            Assert.Equal(fields.OAuthKey(ExternalProvider.Google, "legacy-google-id"), login.ProviderUserId);
            Assert.Equal("legacy-google-id", fields.Unprotect(ProtectedFields.OAuthId, login.ProviderUserIdEncrypted));
        }
        var r = await f.CreatePlayerAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Send(HttpMethod.Post, "/api/users/me/phone", r.Token, new { phone })).StatusCode);
        Assert.Equal(phone[..^3] + "***", (await f.Send(HttpMethod.Get, "/api/auth/me", p.Token).DataAsync<UserDto>()).PhoneMasked);
    }

    [Fact]
    public void The_key_ring_is_encrypted_with_the_master_key_and_useless_without_it()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kultvibe-keyring-test", Guid.NewGuid().ToString("N"));
        var master = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var index = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        IServiceProvider Build(string masterKey)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataProtection:KeysPath"] = dir, ["DataProtection:MasterKey"] = masterKey, ["Encryption:IndexKey"] = index,
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            DataProtectionSetup.AddFieldEncryption(services, config, Path.GetTempPath(), isProduction: true);
            return services.BuildServiceProvider();
        }
        try
        {
            var protector = Build(master).GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
            var secret = protector.Protect("2348031234567");
            var files = Directory.GetFiles(dir, "*.xml");
            Assert.NotEmpty(files);
            foreach (var file in files)
            {
                var xml = File.ReadAllText(file);
                Assert.Contains("aesGcmEncrypted", xml);
                Assert.DoesNotContain("<masterKey", xml);
            }
            // Same folder and master key (a restart, or a restore from backup): still readable.
            Assert.Equal("2348031234567", Build(master).GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(secret));
            // The key files alone are useless.
            var wrong = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            Assert.ThrowsAny<Exception>(() => Build(wrong).GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(secret));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Production_refuses_to_start_without_the_keys()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataProtection:KeysPath"] = Path.GetTempPath() }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => DataProtectionSetup.AddFieldEncryption(new ServiceCollection(), config, Path.GetTempPath(), isProduction: true));
        Assert.Contains("DataProtection:MasterKey", ex.Message);
    }
}
