using Simform.Data.Auditing.Internal;

namespace Simform.Data.Auditing.Tests.Redaction;

/// <summary>
/// The default name convention matches by word, so common variants of the secret names are masked
/// without any configuration, while unrelated names that merely contain the letters are not.
/// </summary>
public sealed class SensitiveNameMatchingTests
{
    [Theory]
    [InlineData("Password")]
    [InlineData("UserPassword")]
    [InlineData("password_hash")]
    [InlineData("ResetToken")]
    [InlineData("refresh-token")]
    [InlineData("StripeApiKey")]
    [InlineData("APIKey")]
    [InlineData("Apikey")]
    [InlineData("client_secret")]
    [InlineData("ClientSecretValue")]
    [InlineData("CustomerSsn")]
    [InlineData("CreditCardNumber")]
    [InlineData("DbConnectionString")]
    public void Variants_of_the_default_names_are_sensitive(string name) =>
        SensitiveNameMatcher.IsSensitive(name, new AuditOptions()).ShouldBeTrue();

    [Theory]
    [InlineData("UserName")]
    [InlineData("Lessons")]
    [InlineData("Passport")]
    [InlineData("Tokenizer")]
    [InlineData("Secretary")]
    [InlineData("Keyboard")]
    [InlineData("CardHolderName")]
    public void Names_that_only_contain_the_letters_are_not_sensitive(string name) =>
        SensitiveNameMatcher.IsSensitive(name, new AuditOptions()).ShouldBeFalse();

    [Fact]
    public void The_allow_list_exempts_an_exact_name_only()
    {
        var options = new AuditOptions();
        options.NonSensitivePropertyNames.Add("TokenCount");

        SensitiveNameMatcher.IsSensitive("TokenCount", options).ShouldBeFalse();
        SensitiveNameMatcher.IsSensitive("tokencount", options).ShouldBeFalse();
        SensitiveNameMatcher.IsSensitive("ResetToken", options).ShouldBeTrue();
    }

    [Fact]
    public void Custom_entries_match_by_word_too()
    {
        var options = new AuditOptions();
        options.SensitivePropertyNames.Add("NationalId");

        SensitiveNameMatcher.IsSensitive("SpouseNationalId", options).ShouldBeTrue();
        SensitiveNameMatcher.IsSensitive("national_id", options).ShouldBeTrue();
        SensitiveNameMatcher.IsSensitive("Nation", options).ShouldBeFalse();
    }

    [Fact]
    public void Clearing_the_list_turns_the_convention_off()
    {
        var options = new AuditOptions();
        options.SensitivePropertyNames.Clear();

        SensitiveNameMatcher.IsSensitive("UserPassword", options).ShouldBeFalse();
    }
}
