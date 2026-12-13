using KultVibe.Domain.Enums;
using KultVibe.Domain.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KultVibe.Infrastructure.Persistence.Configurations;

// Identity module tables (TDD section 4). Enums are stored as strings; all timestamps UTC.

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("Users");
        builder.HasKey(u => u.Id);
        builder.Property(u => u.Email).HasMaxLength(255).IsRequired();
        builder.HasIndex(u => u.Email).IsUnique();
        builder.Property(u => u.Handle).HasMaxLength(20);
        builder.Property(u => u.HandleNormalized).HasMaxLength(20);
        // Unique only among users that have a handle (filtered index).
        builder.HasIndex(u => u.HandleNormalized).IsUnique().HasFilter("[HandleNormalized] IS NOT NULL");
        builder.Property(u => u.PasswordHash).HasMaxLength(500);
        builder.Property(u => u.UserType).HasConversion<string>().HasMaxLength(20).HasDefaultValue(UserType.Gamer).IsRequired();
        builder.Property(u => u.CompanyName).HasMaxLength(150);
        builder.Property(u => u.Interests).HasMaxLength(100);
        builder.Property(u => u.PrimaryVertical).HasConversion<string>().HasMaxLength(50).IsRequired(false);
        builder.Property(u => u.Games).HasMaxLength(500);
        builder.Property(u => u.City).HasMaxLength(80);
        builder.Ignore(u => u.IsEmailVerified);

        // Phase 2 profile, phone, Founding and referral columns (all nullable or defaulted: additive).
        builder.Property(u => u.Bio).HasMaxLength(280);
        builder.Property(u => u.AvatarUrl).HasMaxLength(500);
        builder.Property(u => u.AvatarPublicId).HasMaxLength(200);
        builder.Property(u => u.Region).HasMaxLength(40);
        builder.Property(u => u.MainGame).HasMaxLength(40);
        builder.Property(u => u.Phone).HasMaxLength(13);
        builder.HasIndex(u => u.Phone).IsUnique().HasFilter("[Phone] IS NOT NULL");
        // Prompt 5: encrypted phone plus a keyed hash for uniqueness (additive).
        builder.Property(u => u.PhoneEncrypted).HasMaxLength(1000);
        builder.Property(u => u.PhoneHash).HasMaxLength(64);
        builder.HasIndex(u => u.PhoneHash).IsUnique().HasFilter("[PhoneHash] IS NOT NULL");
        // Prompt 5: encrypted phone plus a keyed hash for uniqueness (additive).
        builder.Property(u => u.PhoneEncrypted).HasMaxLength(1000);
        builder.Property(u => u.PhoneHash).HasMaxLength(64);
        builder.HasIndex(u => u.PhoneHash).IsUnique().HasFilter("[PhoneHash] IS NOT NULL");
        builder.Property(u => u.IsFoundingMember).HasDefaultValue(false);
        builder.HasIndex(u => u.FoundingNumber).IsUnique().HasFilter("[FoundingNumber] IS NOT NULL");
        builder.Property(u => u.ReferralCode).HasMaxLength(20);
        builder.HasIndex(u => u.ReferralCode).IsUnique().HasFilter("[ReferralCode] IS NOT NULL");
        builder.Property(u => u.ReferredByCode).HasMaxLength(20);
        builder.Property(u => u.Source).HasMaxLength(50);
        builder.HasIndex(u => u.Source);
        builder.HasIndex(u => u.City);

        // Prompt 4 consent columns (nullable or defaulted: additive).
        builder.Property(u => u.TermsVersion).HasMaxLength(20);
        builder.Property(u => u.MarketingConsent).HasDefaultValue(false);

        builder.HasMany(u => u.Roles).WithOne().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(u => u.Roles).AutoInclude();
    }
}

public class UserRoleConfiguration : IEntityTypeConfiguration<UserRole>
{
    public void Configure(EntityTypeBuilder<UserRole> builder)
    {
        builder.ToTable("UserRoles");
        builder.HasKey(r => new { r.UserId, r.Role });
        builder.Property(r => r.Role).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(r => r.Role);
    }
}

public class OtpCodeConfiguration : IEntityTypeConfiguration<OtpCode>
{
    public void Configure(EntityTypeBuilder<OtpCode> builder)
    {
        builder.ToTable("OtpCodes");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Purpose).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.CodeHash).HasMaxLength(100).IsRequired();
        builder.HasIndex(o => new { o.UserId, o.Purpose, o.CreatedAt });
        builder.Property(o => o.Destination).HasMaxLength(13);
        builder.Property(o => o.DestinationEncrypted).HasMaxLength(1000);
        builder.Property(o => o.DestinationEncrypted).HasMaxLength(1000);
        builder.Property(o => o.ProviderMessageId).HasMaxLength(100);
        builder.HasIndex(o => o.ProviderMessageId).HasFilter("[ProviderMessageId] IS NOT NULL");
        builder.Property(o => o.DeliveryStatus).HasMaxLength(60);
        builder.HasOne<User>().WithMany().HasForeignKey(o => o.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.TokenHash).HasMaxLength(100).IsRequired();
        builder.HasIndex(t => t.TokenHash).IsUnique();
        builder.HasIndex(t => t.FamilyId);
        builder.HasIndex(t => t.UserId);
        builder.Property(t => t.RevokedReason).HasMaxLength(40);
        builder.Property(t => t.CreatedByIp).HasMaxLength(64);
        builder.Property(t => t.RowVersion).IsRowVersion();
        builder.Property(t => t.MfaVerifiedAt);
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class ExternalLoginConfiguration : IEntityTypeConfiguration<ExternalLogin>
{
    public void Configure(EntityTypeBuilder<ExternalLogin> builder)
    {
        builder.ToTable("ExternalLogins");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Provider).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.ProviderUserId).HasMaxLength(200).IsRequired();
        builder.Property(e => e.Email).HasMaxLength(255);
        builder.Property(e => e.ProviderUserIdEncrypted).HasMaxLength(1000);
        builder.HasIndex(e => new { e.Provider, e.ProviderUserId }).IsUnique();
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class OAuthFlowConfiguration : IEntityTypeConfiguration<OAuthFlow>
{
    public void Configure(EntityTypeBuilder<OAuthFlow> builder)
    {
        builder.ToTable("OAuthFlows");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Provider).HasConversion<string>().HasMaxLength(20);
        builder.Property(f => f.StateHash).HasMaxLength(100).IsRequired();
        builder.HasIndex(f => f.StateHash).IsUnique();
        builder.Property(f => f.CodeVerifier).HasMaxLength(128).IsRequired();
        builder.Property(f => f.ReturnTo).HasMaxLength(200).IsRequired();
        builder.Property(f => f.ExchangeCodeHash).HasMaxLength(100);
        builder.HasIndex(f => f.ExchangeCodeHash).IsUnique().HasFilter("[ExchangeCodeHash] IS NOT NULL");
    }
}

public class UserMfaConfiguration : IEntityTypeConfiguration<UserMfa>
{
    public void Configure(EntityTypeBuilder<UserMfa> builder)
    {
        builder.ToTable("UserMfa");
        builder.HasKey(m => m.UserId);
        builder.Property(m => m.SecretEncrypted).HasMaxLength(1000);
        builder.Property(m => m.PendingSecretEncrypted).HasMaxLength(1000);
        builder.Ignore(m => m.IsEnabled);
        builder.HasOne<User>().WithOne().HasForeignKey<UserMfa>(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class MfaRecoveryCodeConfiguration : IEntityTypeConfiguration<MfaRecoveryCode>
{
    public void Configure(EntityTypeBuilder<MfaRecoveryCode> builder)
    {
        builder.ToTable("MfaRecoveryCodes");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.CodeHash).HasMaxLength(100).IsRequired();
        builder.HasIndex(c => c.UserId);
        builder.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
