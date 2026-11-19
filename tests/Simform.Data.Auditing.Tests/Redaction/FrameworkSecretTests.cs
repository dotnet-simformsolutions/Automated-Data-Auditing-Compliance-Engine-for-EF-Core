using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Redaction;

/// <summary>
/// Secrets that live in generically named columns of framework-owned tables: ASP.NET Core Identity's
/// authenticator keys and recovery codes (<c>AspNetUserTokens.Value</c>) and the Data Protection
/// key ring (<c>DataProtectionKeys.Xml</c>). No name convention can catch <c>Value</c> or
/// <c>Xml</c>, so they are masked by declaring type, with the real framework types used here.
/// </summary>
public sealed class FrameworkSecretTests
{
    private const string Canary = "CANARY-7f3c";

    [Fact]
    public async Task Identity_tokens_data_protection_keys_and_identity_user_secrets_are_masked_by_default()
    {
        await using var host = await ContextHost<IdentityAuditContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Users.Add(new IdentityUser
            {
                Id = "u1",
                UserName = "alice",
                PasswordHash = $"{Canary}-hash",
                SecurityStamp = $"{Canary}-stamp",
            });
            db.UserTokens.Add(new IdentityUserToken<string>
            {
                UserId = "u1",
                LoginProvider = "[AspNetUserStore]",
                Name = "AuthenticatorKey",
                Value = $"{Canary}-totp-seed",
            });
            db.DataProtectionKeys.Add(new DataProtectionKey
            {
                FriendlyName = "key-1",
                Xml = $"<key><masterKey>{Canary}-key-material</masterKey></key>",
            });
            return await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(3);
        AssertNoCanary(records);

        var token = records.Single(r => r.EntityType.EndsWith("IdentityUserToken<string>", StringComparison.Ordinal));
        token.NewValues!.ShouldContain("\"Value\":\"***\"");
        token.NewValues!.ShouldContain("AuthenticatorKey", Case.Sensitive, "the token's name is not secret and stays readable");

        var key = records.Single(r => r.EntityType.EndsWith(nameof(DataProtectionKey), StringComparison.Ordinal));
        key.NewValues!.ShouldContain("\"Xml\":\"***\"");
        key.NewValues!.ShouldContain("key-1");
    }

    [Fact]
    public async Task A_derived_token_type_with_a_different_key_type_is_still_masked()
    {
        await using var host = await ContextHost<DerivedTokenContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Tokens.Add(new ApplicationUserToken
            {
                UserId = Guid.CreateVersion7(),
                LoginProvider = "[AspNetUserStore]",
                Name = "RecoveryCodes",
                Value = $"{Canary}-codes",
            });
            return await db.SaveChangesAsync();
        });

        AssertNoCanary(await host.GetAuditEntriesAsync());
    }

    [Theory]
    [InlineData(nameof(SecretBearer.Pin))]
    [InlineData(nameof(SecretBearer.Otp))]
    [InlineData(nameof(SecretBearer.Passcode))]
    [InlineData(nameof(SecretBearer.SecurityStamp))]
    [InlineData(nameof(SecretBearer.AuthenticatorKey))]
    [InlineData(nameof(SecretBearer.RecoveryCodes))]
    [InlineData(nameof(SecretBearer.Cvc))]
    [InlineData(nameof(SecretBearer.Credentials))]
    public async Task Common_one_time_and_stamp_names_are_masked_by_default(string property)
    {
        await using var host = await ContextHost<SecretBearerContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            var bearer = new SecretBearer();
            typeof(SecretBearer).GetProperty(property)!.SetValue(bearer, $"{Canary}-{property}");
            db.Bearers.Add(bearer);
            return await db.SaveChangesAsync();
        });

        var record = (await host.GetAuditEntriesAsync()).Single();
        record.NewValues!.ShouldContain($"\"{property}\":\"***\"");
        AssertNoCanary([record]);
    }

    [Fact]
    public async Task NonSensitivePropertyNames_does_not_unmask_a_type_rule_but_removing_the_rule_does()
    {
        await using (var host = await ContextHost<IdentityAuditContext>.CreateAsync(o => o.NonSensitivePropertyNames.Add("Value")))
        {
            await SaveTokenAsync(host);
            AssertNoCanary(await host.GetAuditEntriesAsync());
        }

        await using (var host = await ContextHost<IdentityAuditContext>.CreateAsync(o => o.SensitiveEntityProperties.Clear()))
        {
            await SaveTokenAsync(host);
            (await host.GetAuditEntriesAsync())
                .Single(r => r.EntityType.Contains("IdentityUserToken", StringComparison.Ordinal))
                .NewValues!.ShouldContain(Canary, Case.Sensitive, "an explicit opt-out is honoured");
        }

        static Task<int> SaveTokenAsync(ContextHost<IdentityAuditContext> host) => host.InScopeAsync(db =>
        {
            db.Users.Add(new IdentityUser { Id = "u", UserName = "u" });
            db.UserTokens.Add(new IdentityUserToken<string> { UserId = "u", LoginProvider = "p", Name = "n", Value = Canary });
            return db.SaveChangesAsync();
        });
    }

    [Fact]
    public void A_malformed_type_rule_fails_validation_at_startup()
    {
        var options = new AuditOptions();
        options.SensitiveEntityProperties.Add("NoDotHere");

        var result = new AuditOptionsValidator().Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("NoDotHere");
    }

    private static void AssertNoCanary(IEnumerable<AuditEntry> records)
    {
        foreach (var record in records)
        {
            var columns = new[] { record.OldValues, record.NewValues, record.MetadataJson, record.EntityId, record.EntityKeyJson };
            columns.ShouldAllBe(c => c == null || !c.Contains(Canary), $"secret leaked into the audit record for {record.EntityType}");
        }
    }
}

internal sealed class IdentityAuditContext(DbContextOptions<IdentityAuditContext> options)
    : IdentityDbContext(options), IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyAuditingConfiguration();
    }
}

internal sealed class ApplicationUserToken : IdentityUserToken<Guid>;

internal sealed class DerivedTokenContext(DbContextOptions<DerivedTokenContext> options) : DbContext(options)
{
    public DbSet<ApplicationUserToken> Tokens => Set<ApplicationUserToken>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApplicationUserToken>().HasKey(t => new { t.UserId, t.LoginProvider, t.Name });
        modelBuilder.ApplyAuditingConfiguration();
    }
}

internal sealed class SecretBearer
{
    public int Id { get; set; }

    public string? Pin { get; set; }

    public string? Otp { get; set; }

    public string? Passcode { get; set; }

    public string? SecurityStamp { get; set; }

    public string? AuthenticatorKey { get; set; }

    public string? RecoveryCodes { get; set; }

    public string? Cvc { get; set; }

    public string? Credentials { get; set; }
}

internal sealed class SecretBearerContext(DbContextOptions<SecretBearerContext> options) : DbContext(options)
{
    public DbSet<SecretBearer> Bearers => Set<SecretBearer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyAuditingConfiguration();
}
