using FluentValidation;
using KultVibe.Domain.Common;
using KultVibe.Domain.Enums;

namespace KultVibe.Application.Identity;

/// <summary>Shared rules. Messages are stable: the frontend maps them to fields by keyword.</summary>
internal static class AuthRules
{
    public const int PasswordMin = 8;
    public const int PasswordMax = 128;
    public static readonly string[] UserTypes = Enum.GetNames<UserType>();

    public static IRuleBuilderOptions<T, string> ValidEmail<T>(this IRuleBuilder<T, string> rule) => rule
        .NotEmpty().WithMessage("Email is required")
        .EmailAddress().WithMessage("Please enter a valid email address")
        .MaximumLength(255).WithMessage("Email must be 255 characters or fewer");

    // TDD 9: minimum length only, so long passphrases are never blocked.
    public static IRuleBuilderOptions<T, string> ValidPassword<T>(this IRuleBuilder<T, string> rule) => rule
        .NotEmpty().WithMessage("Password is required")
        .MinimumLength(PasswordMin).WithMessage($"Password must be at least {PasswordMin} characters")
        .MaximumLength(PasswordMax).WithMessage($"Password must be {PasswordMax} characters or fewer");

    public static IRuleBuilderOptions<T, string?> ValidHandle<T>(this IRuleBuilder<T, string?> rule) => rule
        .Matches("^[A-Za-z0-9_]{3,20}$").WithMessage("Handle must be 3 to 20 letters, numbers or underscores");

    public static IRuleBuilderOptions<T, string?> ValidUserType<T>(this IRuleBuilder<T, string?> rule) => rule
        .Must(v => UserTypes.Contains(v?.Trim(), StringComparer.OrdinalIgnoreCase))
        .WithMessage("User type must be one of: Gamer, Creator, Brand");

    public static IRuleBuilderOptions<T, string[]?> ValidInterests<T>(this IRuleBuilder<T, string[]?> rule) => rule
        .Must(values => values is null || (values.Length <= 3 && values.All(v =>
            WaitlistInterests.AllowedValues.Contains(v?.Trim(), StringComparer.OrdinalIgnoreCase))))
        .WithMessage("Interests must be any of: Music, Tech, Lifestyle");

    public static IRuleBuilderOptions<T, string> ValidOtp<T>(this IRuleBuilder<T, string> rule) => rule
        .NotEmpty().WithMessage("Code is required")
        .Matches("^[0-9]{6}$").WithMessage("Code must be 6 digits");

    public static bool IsBrand(string? userType)
        => string.Equals(userType?.Trim(), nameof(UserType.Brand), StringComparison.OrdinalIgnoreCase);
}

public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.Email).ValidEmail();
        RuleFor(x => x.Password).ValidPassword();
        RuleFor(x => x.Handle).ValidHandle().When(x => x.Handle is not null);
        RuleFor(x => x.UserType).ValidUserType().When(x => x.UserType is not null);
        RuleFor(x => x.CompanyName)
            .NotEmpty().WithMessage("Company name is required for brands")
            .When(x => AuthRules.IsBrand(x.UserType));
        RuleFor(x => x.CompanyName).MaximumLength(150);
        RuleFor(x => x.Interests).ValidInterests();
        RuleFor(x => x.ReferralCode).MaximumLength(40);
        RuleFor(x => x.Source).MaximumLength(50);
        RuleFor(x => x.AcceptTerms).Equal(true).WithMessage(LegalTerms.MustAcceptMessage);
    }
}

public sealed class VerifyOtpRequestValidator : AbstractValidator<VerifyOtpRequest>
{
    public VerifyOtpRequestValidator()
    {
        RuleFor(x => x.Email).ValidEmail();
        RuleFor(x => x.Code).ValidOtp();
    }
}

public sealed class ResendOtpRequestValidator : AbstractValidator<ResendOtpRequest>
{
    public ResendOtpRequestValidator() => RuleFor(x => x.Email).ValidEmail();
}

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Email).ValidEmail();
        RuleFor(x => x.Password).NotEmpty().WithMessage("Password is required").MaximumLength(AuthRules.PasswordMax);
    }
}

public sealed class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator() => RuleFor(x => x.Email).ValidEmail();
}

public sealed class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Email).ValidEmail();
        RuleFor(x => x.Code).ValidOtp();
        RuleFor(x => x.NewPassword).ValidPassword();
    }
}

public sealed class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest>
{
    public UpdateProfileRequestValidator()
    {
        RuleFor(x => x.Handle).ValidHandle().When(x => x.Handle is not null);
        RuleFor(x => x.UserType).ValidUserType().When(x => x.UserType is not null);
        RuleFor(x => x.CompanyName).MaximumLength(150);
        RuleFor(x => x.Games)
            .Must(g => g is null || (g.Length <= 10 && g.All(v => !string.IsNullOrWhiteSpace(v) && v.Trim().Length <= 40)))
            .WithMessage("Games must be at most 10 names of 40 characters or fewer");
        RuleFor(x => x.City)
            .Must(c => string.IsNullOrWhiteSpace(c) || KultVibe.Domain.Profiles.ProfileValues.Canonical(c, KultVibe.Domain.Profiles.ProfileValues.Cities) is not null)
            .WithMessage("City must be Lagos, Abuja, Port Harcourt, Ibadan or Other");
        RuleFor(x => x.Region)
            .Must(c => string.IsNullOrWhiteSpace(c) || KultVibe.Domain.Profiles.ProfileValues.Canonical(c, KultVibe.Domain.Profiles.ProfileValues.Regions) is not null)
            .WithMessage("Region must be one of the six zones");
        RuleFor(x => x.Bio).MaximumLength(280).WithMessage("Bio must be 280 characters or fewer");
        RuleFor(x => x.MainGame).MaximumLength(40).WithMessage("Main game must be 40 characters or fewer");
        RuleFor(x => x.Interests).ValidInterests();
    }
}
