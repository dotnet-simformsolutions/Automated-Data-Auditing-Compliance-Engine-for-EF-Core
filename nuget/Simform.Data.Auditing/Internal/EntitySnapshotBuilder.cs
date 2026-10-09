using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Simform.Data.Auditing.Internal;

/// <summary>Which side of the change a snapshot reads.</summary>
internal enum SnapshotValueSource
{
    /// <summary>The values EF believes the database holds, read before the batch executes.</summary>
    Original,

    /// <summary>The values being written, read after the batch executes.</summary>
    Current,
}

/// <summary>
/// Reads values off an <see cref="EntityEntry"/> into an <see cref="EntitySnapshot"/>.
/// </summary>
/// <remarks>
/// All access goes through <see cref="PropertyEntry"/>, which uses the compiled accessors EF already
/// built. There is no reflection here, and shadow properties need no special handling.
/// </remarks>
internal static class EntitySnapshotBuilder
{
    /// <summary>Builds a snapshot of one entry, folding in its owned references.</summary>
    /// <param name="entry">The entry to read.</param>
    /// <param name="plan">The cached plan for the entry type.</param>
    /// <param name="cache">The plan cache, used for owned types.</param>
    /// <param name="options">The auditing options.</param>
    /// <param name="source">Whether to read original or current values.</param>
    /// <param name="restrictTo">
    /// When supplied, only these property names are captured, plus the primary key. Used by
    /// <see cref="ModifiedValueCapture.ChangedOnly"/>.
    /// </param>
    /// <param name="consumedOwned">Collects the owned entries folded into this snapshot.</param>
    public static EntitySnapshot Build(
        EntityEntry entry,
        AuditEntityPlan plan,
        AuditPlanCache cache,
        AuditOptions options,
        SnapshotValueSource source,
        IReadOnlySet<string>? restrictTo = null,
        HashSet<object>? consumedOwned = null)
    {
        var snapshot = new EntitySnapshot();

        foreach (var property in plan.Properties)
        {
            if (restrictTo is not null
                && !restrictTo.Contains(property.Name)
                && !property.Property.IsPrimaryKey())
            {
                continue;
            }

            object? value;
            if (property.Behavior == AuditPropertyBehavior.Mask)
            {
                value = new AuditValueMarker(options.MaskText);
            }
            else
            {
                var propertyEntry = entry.Property(property.Name);
                value = source == SnapshotValueSource.Original
                    ? propertyEntry.OriginalValue
                    : propertyEntry.CurrentValue;
            }

            snapshot.Scalars.Add(new KeyValuePair<string, object?>(property.Name, value));
        }

        foreach (var navigation in plan.OwnedReferences)
        {
            var target = entry.Reference(navigation.Name).TargetEntry;
            if (target is null)
            {
                snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(navigation.Name, null));
                continue;
            }

            consumedOwned?.Add(target.Entity);

            var ownedPlan = cache.GetPlan(target.Metadata);
            if (!ownedPlan.IsAudited)
            {
                continue;
            }

            // A deleted owner has no meaningful current values for its owned parts.
            var ownedSource = target.State == EntityState.Detached ? SnapshotValueSource.Original : source;

            var nested = Build(
                target,
                ownedPlan,
                cache,
                options,
                ownedSource,
                restrictTo: null,
                consumedOwned);

            snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(navigation.Name, nested));
        }

        return snapshot;
    }

    /// <summary>
    /// Returns the names of the properties EF reports as modified, including those on nested owned
    /// references, path-qualified as <c>Navigation.Property</c>.
    /// </summary>
    /// <param name="entry">The entry to inspect.</param>
    /// <param name="plan">The cached plan for the entry type.</param>
    /// <param name="cache">The plan cache, used for owned types.</param>
    public static List<string> GetChangedProperties(EntityEntry entry, AuditEntityPlan plan, AuditPlanCache cache)
    {
        var changed = new List<string>();

        foreach (var property in plan.Properties)
        {
            if (entry.Property(property.Name).IsModified)
            {
                changed.Add(property.Name);
            }
        }

        foreach (var navigation in plan.OwnedReferences)
        {
            var target = entry.Reference(navigation.Name).TargetEntry;
            if (target is null)
            {
                continue;
            }

            var ownedPlan = cache.GetPlan(target.Metadata);
            if (!ownedPlan.IsAudited)
            {
                continue;
            }

            foreach (var name in GetChangedProperties(target, ownedPlan, cache))
            {
                changed.Add($"{navigation.Name}.{name}");
            }
        }

        return changed;
    }
}
