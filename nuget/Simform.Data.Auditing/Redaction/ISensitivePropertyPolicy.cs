using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;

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
    /// <item><description>The configured sensitive-name convention.</description></item>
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

    private bool IsSensitiveByName(string name)
    {
        // Ordinal-ignore-case: property names are identifiers, so culture rules must not apply.
        for (var i = 0; i < _options.SensitivePropertyNames.Count; i++)
        {
            if (string.Equals(_options.SensitivePropertyNames[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
