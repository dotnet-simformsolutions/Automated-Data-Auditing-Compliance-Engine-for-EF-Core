namespace Simform.Data.Auditing;

/// <summary>
/// Opt-in presets. Nothing here is applied automatically — see
/// <see cref="AuditOptions.SensitivePropertyNames"/> for why the package never masks a property by
/// name unless the application has explicitly asked it to.
/// </summary>
public static class AuditingDefaults
{
    /// <summary>
    /// Property names that are conventionally sensitive across most applications: credentials,
    /// tokens and a few common PII fields.
    /// </summary>
    /// <remarks>
    /// A starting point, not a guarantee — every application has its own sensitive properties this
    /// list cannot know about (a custom <c>NationalId</c>, an internal <c>SecurityAnswer</c>, and so
    /// on), which is exactly why <see cref="AuditOptions.SensitivePropertyNames"/> stays a plain,
    /// editable list rather than a fixed enum. Add to it directly for anything specific to your
    /// domain, alongside this preset — see <see cref="AuditingDefaultsExtensions.UseCommonSensitivePropertyNames"/>.
    /// </remarks>
    public static IReadOnlyList<string> CommonSensitivePropertyNames { get; } =
    [
        "Password", "PasswordHash", "PasswordSalt", "Token", "RefreshToken", "AccessToken",
        "Secret", "ClientSecret", "ApiKey", "PrivateKey", "Ssn", "SocialSecurityNumber",
        "CreditCard", "CardNumber", "Cvv",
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
    /// The one-line opt-in the package deliberately does not do for you automatically:
    /// <code>
    /// services.AddSimformAuditing(o =>
    /// {
    ///     o.UseCommonSensitivePropertyNames();
    ///     o.SensitivePropertyNames.Add("NationalId");   // plus anything specific to your domain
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
