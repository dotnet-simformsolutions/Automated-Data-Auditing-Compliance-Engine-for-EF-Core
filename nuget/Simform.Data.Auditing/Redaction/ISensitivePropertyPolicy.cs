using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.Internal;

namespace Simform.Data.Auditing;

/// <summary>
/// Decides how each property is treated when building an audit snapshot.
/// </summary>
/// <remarks>
/// Consulted once per property per entity type, when the cached plan is built — never on the save
/// hot path.
/// </remarks>
public interface ISensitivePropertyPolicy
{
    /// <summary>Classifies a single property.</summary>
    /// <param name="modelProperty">The EF property being classified.</param>
    /// <returns>Whether to include, mask or omit the property.</returns>
    AuditPropertyBehavior Classify(IProperty modelProperty);
}

/// <summary>
/// The default policy: model configuration, then attributes, then the name convention.
/// </summary>
/// <param name="options">The auditing options supplying the sensitive-name list and behaviour.</param>
public sealed class DefaultSensitivePropertyPolicy(IOptions<AuditOptions> options) : ISensitivePropertyPolicy
{
    private readonly AuditOptions _options = options.Value;

    /// <inheritdoc />
    /// <remarks>
    /// Resolution order, first match wins:
    /// <list type="number">
    /// <item><description>Model annotations set by <c>IsAuditIgnored()</c> / <c>IsAuditMasked()</c>.</description></item>
    /// <item><description><see cref="AuditIgnoreAttribute"/> and <see cref="AuditMaskedAttribute"/>.</description></item>
    /// <item><description>The configured sensitive-name convention, matched by word (see <see cref="AuditOptions.SensitivePropertyNames"/>).</description></item>
    /// <item><description>In opt-in mode, anything not marked <see cref="AuditedAttribute"/> is omitted.</description></item>
    /// </list>
    /// </remarks>
    public AuditPropertyBehavior Classify(IProperty modelProperty)
    {
        ArgumentNullException.ThrowIfNull(modelProperty);

        var property = modelProperty;

        if (property.FindAnnotation(AuditAnnotations.Excluded)?.Value is true)
        {
            return AuditPropertyBehavior.Omit;
        }

        if (property.FindAnnotation(AuditAnnotations.Masked)?.Value is true)
        {
            return SensitiveBehavior;
        }

        var info = property.PropertyInfo;
        if (info is not null)
        {
            if (info.IsDefined(typeof(AuditIgnoreAttribute), inherit: true))
            {
                return AuditPropertyBehavior.Omit;
            }

            if (info.IsDefined(typeof(AuditMaskedAttribute), inherit: true))
            {
                return SensitiveBehavior;
            }
        }

        if (SensitiveTypeRules.Matches(property.DeclaringType.ClrType, property.Name, _options.SensitiveEntityProperties))
        {
            return SensitiveBehavior;
        }

        if (IsSensitiveByName(property.Name))
        {
            return SensitiveBehavior;
        }

        if (_options.CaptureMode == AuditCaptureMode.OptIn)
        {
            var optedIn =
                property.FindAnnotation(AuditAnnotations.Included)?.Value is true
                || info?.IsDefined(typeof(AuditedAttribute), inherit: true) == true;

            if (!optedIn)
            {
                return AuditPropertyBehavior.Omit;
            }
        }

        return AuditPropertyBehavior.Include;
    }

    private AuditPropertyBehavior SensitiveBehavior =>
        _options.SensitiveBehavior == SensitiveValueBehavior.Omit
            ? AuditPropertyBehavior.Omit
            : AuditPropertyBehavior.Mask;

    private bool IsSensitiveByName(string name) => SensitiveNameMatcher.IsSensitive(name, _options);
}

/// <summary>Matches <see cref="AuditOptions.SensitiveEntityProperties"/> rules against a declaring type.</summary>
internal static class SensitiveTypeRules
{
    public static bool Matches(Type declaringType, string propertyName, IList<string> rules)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var separator = rule.LastIndexOf('.');
            if (separator <= 0
                || !string.Equals(rule[(separator + 1)..], propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var typeName = rule.AsSpan(0, separator);
            for (var type = declaringType; type is not null && type != typeof(object); type = type.BaseType)
            {
                if (NameMatches(type, typeName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool NameMatches(Type type, ReadOnlySpan<char> candidate)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var shortName = StripArity(definition.Name);
        var fullName = definition.Namespace is { Length: > 0 } ns ? $"{ns}.{shortName}" : shortName;

        return candidate.Equals(fullName, StringComparison.OrdinalIgnoreCase)
            || candidate.Equals(shortName, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }
}

/// <summary>
/// The EF model annotation names this package reads and writes.
/// </summary>
public static class AuditAnnotations
{
    /// <summary>Marks a property or entity type as excluded from auditing.</summary>
    public const string Excluded = "Simform:Auditing:Excluded";

    /// <summary>Marks a property as captured but masked.</summary>
    public const string Masked = "Simform:Auditing:Masked";

    /// <summary>Marks a property or entity type as explicitly audited, for opt-in mode.</summary>
    public const string Included = "Simform:Auditing:Included";
}
