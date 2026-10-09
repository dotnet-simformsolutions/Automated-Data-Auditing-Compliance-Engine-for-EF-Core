using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// Builds and caches the per-entity-type auditing decision.
/// </summary>
/// <remarks>
/// <para>
/// Deciding which properties to audit for an entity type is the expensive part of auditing: it walks
/// every property, consults the sensitivity policy and resolves owned navigations. Doing that per
/// save would dominate the cost, so it is done once per entity type and cached here.
/// </para>
/// <para>
/// Keyed by entity type instance, which EF caches per model, so entries live exactly as long as the
/// model does. Public only because it appears in the interceptor's constructor; the cached plan
/// itself is an implementation detail.
/// </para>
/// </remarks>
/// <param name="options">The auditing options.</param>
/// <param name="sensitivePolicy">The policy classifying each property.</param>
/// <param name="logger">The logger.</param>
public sealed partial class AuditPlanCache(
    IOptions<AuditOptions> options,
    ISensitivePropertyPolicy sensitivePolicy,
    ILogger<AuditPlanCache> logger)
{
    private readonly ConcurrentDictionary<IEntityType, AuditEntityPlan> _plans = new();
    private readonly AuditOptions _options = options.Value;

    /// <summary>Returns the cached plan for an entity type, building it on first use.</summary>
    /// <param name="entityType">The entity type to plan for.</param>
    internal AuditEntityPlan GetPlan(IEntityType entityType) =>
        _plans.GetOrAdd(entityType, static (type, self) => self.BuildPlan(type), this);

    private AuditEntityPlan BuildPlan(IEntityType entityType)
    {
        if (!IsEntityTypeAudited(entityType))
        {
            return AuditEntityPlan.Excluded;
        }

        var key = entityType.FindPrimaryKey();
        if (key is null)
        {
            // A keyless type is a view or a raw-SQL projection. Auditing a row that cannot be
            // identified afterwards is not useful, so skip it and say so once.
            LogKeylessSkipped(logger, entityType.Name);
            return AuditEntityPlan.Excluded;
        }

        var ownership = entityType.FindOwnership();

        return new AuditEntityPlan
        {
            IsAudited = true,
            KeyProperties = [.. key.Properties],
            Properties = BuildProperties(entityType),
            OwnedReferences = BuildOwnedReferences(entityType),
            IsOwned = entityType.IsOwned(),
            IsOwnedCollectionMember = ownership?.PrincipalToDependent?.IsCollection == true,
            EntityTypeName = entityType.Name,
            ClrTypeName = entityType.ClrType.FullName,
        };
    }

    private bool IsEntityTypeAudited(IEntityType entityType)
    {
        // The audit record must never audit itself. Checked here so the cost is paid once.
        if (entityType.ClrType == typeof(AuditEntry))
        {
            return false;
        }

        if (entityType.FindAnnotation(AuditAnnotations.Excluded)?.Value is true)
        {
            return false;
        }

        if (entityType.ClrType.IsDefined(typeof(AuditIgnoreAttribute), inherit: true))
        {
            return false;
        }

        for (var i = 0; i < _options.IgnoredEntities.Count; i++)
        {
            if (MatchesEntityType(_options.IgnoredEntities[i], entityType))
            {
                return false;
            }
        }

        if (_options.CaptureMode == AuditCaptureMode.OptIn)
        {
            return entityType.FindAnnotation(AuditAnnotations.Included)?.Value is true
                || entityType.ClrType.IsDefined(typeof(AuditedAttribute), inherit: true);
        }

        return true;
    }

    private List<AuditPropertyPlan> BuildProperties(IEntityType entityType)
    {
        var plans = new List<AuditPropertyPlan>();

        // entry.Properties covers declared and shadow properties alike, so nothing needs reflection.
        foreach (var property in entityType.GetProperties())
        {
            if (property.IsShadowProperty() && !_options.IncludeShadowProperties && !property.IsPrimaryKey())
            {
                continue;
            }

            if (property.IsConcurrencyToken && !_options.IncludeConcurrencyTokens && !property.IsPrimaryKey())
            {
                continue;
            }

            if (!_options.IncludeDiscriminators
                && !property.IsPrimaryKey()
                && string.Equals(property.Name, entityType.FindDiscriminatorProperty()?.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var behavior = IsIgnoredByConfiguration(entityType, property.Name)
                ? AuditPropertyBehavior.Omit
                : sensitivePolicy.Classify(property);

            // Keys are always captured: without them the record cannot be tied to a row. A key that
            // is also classified sensitive is masked, never omitted.
            if (behavior == AuditPropertyBehavior.Omit && property.IsPrimaryKey())
            {
                behavior = AuditPropertyBehavior.Mask;
            }

            if (behavior == AuditPropertyBehavior.Omit)
            {
                continue;
            }

            plans.Add(new AuditPropertyPlan(property, property.Name, behavior));
        }

        return plans;
    }

    private static bool MatchesEntityType(string candidate, IEntityType entityType) =>
        string.Equals(candidate, entityType.Name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(candidate, entityType.ClrType.FullName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(candidate, entityType.ClrType.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Matches a property against <see cref="AuditOptions.IgnoredProperties"/>, accepting either a
    /// bare name that applies to every type or an entity-qualified name that applies to one.
    /// </summary>
    private bool IsIgnoredByConfiguration(IEntityType entityType, string propertyName)
    {
        for (var i = 0; i < _options.IgnoredProperties.Count; i++)
        {
            var entry = _options.IgnoredProperties[i];
            var separator = entry.LastIndexOf('.');

            if (separator < 0)
            {
                if (string.Equals(entry, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            var qualifier = entry[..separator];
            var name = entry[(separator + 1)..];

            if (string.Equals(name, propertyName, StringComparison.OrdinalIgnoreCase)
                && MatchesEntityType(qualifier, entityType))
            {
                return true;
            }
        }

        return false;
    }

    private List<INavigation> BuildOwnedReferences(IEntityType entityType)
    {
        if (_options.OwnedEntities != OwnedEntityHandling.NestInOwner)
        {
            return [];
        }

        var owned = new List<INavigation>();
        foreach (var navigation in entityType.GetNavigations())
        {
            if (navigation.TargetEntityType.IsOwned() && !navigation.IsCollection)
            {
                owned.Add(navigation);
            }
        }

        return owned;
    }

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Debug,
        Message = "Auditing skipped for keyless entity type {EntityType}: changes cannot be tied to an identifiable row.")]
    private static partial void LogKeylessSkipped(ILogger logger, string entityType);
}
