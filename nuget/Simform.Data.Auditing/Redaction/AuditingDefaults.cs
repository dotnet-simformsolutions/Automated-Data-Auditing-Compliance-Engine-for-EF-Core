namespace Simform.Data.Auditing;

/// <summary>
/// Presets. <see cref="CommonSensitivePropertyNames"/> is the default content of
/// <see cref="AuditOptions.SensitivePropertyNames"/>.
/// </summary>
public static class AuditingDefaults
{
    /// <summary>
    /// Property names that are conventionally sensitive across most applications: credentials,
    /// tokens and a few common PII fields.
    /// </summary>
    /// <remarks>
    /// Masked by default, matched by word: <c>Token</c> also masks <c>ResetToken</c> and
    /// <c>refresh_token</c> (see <see cref="AuditOptions.SensitivePropertyNames"/>). A starting point, not a guarantee — every application has its own sensitive
    /// properties this list cannot know about (a custom <c>NationalId</c>, an internal
    /// <c>SecurityAnswer</c>, and so on), which is exactly why
    /// <see cref="AuditOptions.SensitivePropertyNames"/> stays a plain, editable list rather than a
    /// fixed enum. Add to it for anything specific to your domain.
    /// </remarks>
    public static IReadOnlyList<string> CommonSensitivePropertyNames { get; } =
    [
        "Password", "PasswordHash", "PasswordSalt", "Token", "RefreshToken", "AccessToken",
        "Secret", "ClientSecret", "ApiKey", "PrivateKey", "Ssn", "SocialSecurityNumber",
        "CreditCard", "CardNumber", "Cvv", "Cvc", "Passphrase", "Passcode", "Pin", "Otp",
        "SecurityStamp", "AuthenticatorKey", "RecoveryCode", "RecoveryCodes", "Credential",
        "Credentials", "ConnectionString",
    ];

    /// <summary>
    /// Framework-owned properties that hold secrets under generic names, masked by type rather
    /// than by name. The default content of <see cref="AuditOptions.SensitiveEntityProperties"/>.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><c>IdentityUserToken.Value</c> — ASP.NET Core Identity's authenticator
    /// (TOTP) key, recovery codes and stored external tokens.</description></item>
    /// <item><description><c>DataProtectionKey.Xml</c> — the Data Protection key ring persisted by
    /// <c>PersistKeysToDbContext</c>, which protects authentication cookies and antiforgery
    /// tokens. It is unencrypted at rest unless a key encryptor is configured.</description></item>
    /// </list>
    /// An audit table is append-only, so a secret that reaches it cannot be removed afterwards.
    /// </remarks>
    public static IReadOnlyList<string> FrameworkSensitiveProperties { get; } =
    [
        "Microsoft.AspNetCore.Identity.IdentityUserToken.Value",
        "Microsoft.AspNetCore.DataProtection.EntityFrameworkCore.DataProtectionKey.Xml",
    ];
}

/// <summary>Convenience extensions for opting into <see cref="AuditingDefaults"/>.</summary>
public static class AuditingDefaultsExtensions
{
    /// <summary>
    /// Adds <see cref="AuditingDefaults.CommonSensitivePropertyNames"/> to
    /// <see cref="AuditOptions.SensitivePropertyNames"/>, skipping any name already present.
    /// </summary>
    /// <param name="options">The options to add to.</param>
    /// <returns>The same options, for chaining.</returns>
    /// <remarks>
    /// These names are already in the list by default. This puts them back after the list has been
    /// cleared or replaced, for example by assigning a new list:
    /// <code>
    /// services.AddDataAuditing(o =>
    /// {
    ///     o.SensitivePropertyNames = ["NationalId"];
    ///     o.UseCommonSensitivePropertyNames();   // keep the common secrets masked too
    /// });
    /// </code>
    /// </remarks>
    public static AuditOptions UseCommonSensitivePropertyNames(this AuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        foreach (var name in AuditingDefaults.CommonSensitivePropertyNames)
        {
            var alreadyPresent = false;
            for (var i = 0; i < options.SensitivePropertyNames.Count; i++)
            {
                if (string.Equals(options.SensitivePropertyNames[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyPresent = true;
                    break;
                }
            }

            if (!alreadyPresent)
            {
                options.SensitivePropertyNames.Add(name);
            }
        }

        return options;
    }
}
