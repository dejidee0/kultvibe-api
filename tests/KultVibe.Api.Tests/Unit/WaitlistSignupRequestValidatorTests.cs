using KultVibe.Application.DTOs.Waitlist;
using KultVibe.Application.Validators;

namespace KultVibe.Api.Tests.Unit;

public class WaitlistSignupRequestValidatorTests
{
    private readonly WaitlistSignupRequestValidator _validator = new();

    private static WaitlistSignupRequest Valid(string? userType = "Gamer", string? company = null, string[]? interests = null) => new()
    {
        FullName = "Ada Obi",
        Email = "ada@example.com",
        UserType = userType,
        CompanyName = company,
        Interests = interests,
    };

    [Fact]
    public void Valid_gamer_passes()
        => Assert.True(_validator.Validate(Valid()).IsValid);

    [Fact]
    public void Missing_user_type_is_allowed_and_defaults_later()
        => Assert.True(_validator.Validate(Valid(userType: null)).IsValid);

    [Fact]
    public void Legacy_primary_vertical_is_still_accepted()
    {
        var request = new WaitlistSignupRequest { FullName = "Ada", Email = "ada@example.com", PrimaryVertical = "Gaming" };
        Assert.True(_validator.Validate(request).IsValid);
    }

    [Theory]
    [InlineData("", "Email is required")]
    [InlineData("not-an-email", "Please enter a valid email address")]
    public void Bad_email_returns_the_pinned_message(string email, string message)
    {
        var result = _validator.Validate(new WaitlistSignupRequest { FullName = "Ada", Email = email });
        Assert.Contains(result.Errors, e => e.ErrorMessage == message);
    }

    [Fact]
    public void Missing_full_name_fails()
    {
        var result = _validator.Validate(new WaitlistSignupRequest { Email = "ada@example.com" });
        Assert.Contains(result.Errors, e => e.ErrorMessage == "FullName is required");
    }

    [Fact]
    public void Unknown_user_type_fails()
    {
        var result = _validator.Validate(Valid(userType: "Streamer"));
        Assert.Contains(result.Errors, e => e.ErrorMessage == "User type must be one of: Gamer, Creator, Brand");
    }

    [Fact]
    public void Brand_requires_company_name()
    {
        Assert.Contains(_validator.Validate(Valid(userType: "Brand")).Errors,
            e => e.ErrorMessage == "Company name is required for brands");
        Assert.True(_validator.Validate(Valid(userType: "Brand", company: "Acme")).IsValid);
    }

    [Fact]
    public void Interests_are_limited_to_the_three_allowed_values()
    {
        Assert.True(_validator.Validate(Valid(interests: new[] { "Music", "tech" })).IsValid);
        Assert.False(_validator.Validate(Valid(interests: new[] { "Sports" })).IsValid);
        Assert.False(_validator.Validate(Valid(interests: new[] { "Music", "Tech", "Lifestyle", "Music" })).IsValid);
    }
}
