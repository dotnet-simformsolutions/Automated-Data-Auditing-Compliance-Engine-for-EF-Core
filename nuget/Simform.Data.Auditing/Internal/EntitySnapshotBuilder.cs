using System.Collections;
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

        AppendComplex(snapshot, plan.ComplexProperties, entry, parent: null, options, source, restrictTo);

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

        AppendChangedComplex(changed, prefix: null, plan.ComplexProperties, entry, parent: null);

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

    /// <summary>
    /// Whether any complex property on the entry holds a genuinely different value from its
    /// original. Used to tell a real complex-type change from an attached-but-never-loaded entity.
    /// </summary>
    /// <param name="entry">The entry to inspect.</param>
    /// <param name="plan">The cached plan for the entry type.</param>
    public static bool HasChangedComplexValues(EntityEntry entry, AuditEntityPlan plan) =>
        HasChangedComplexValues(plan.ComplexProperties, entry, parent: null);

    // ------------------------------------------------------------ complex types

    private static void AppendComplex(
        EntitySnapshot snapshot,
        IReadOnlyList<AuditComplexPropertyPlan> plans,
        EntityEntry entry,
        ComplexPropertyEntry? parent,
        AuditOptions options,
        SnapshotValueSource source,
        IReadOnlySet<string>? restrictTo)
    {
        foreach (var complex in plans)
        {
            if (restrictTo is not null && !restrictTo.Contains(complex.Name))
            {
                continue;
            }

            if (complex.Masked)
            {
                snapshot.Scalars.Add(new KeyValuePair<string, object?>(complex.Name, new AuditValueMarker(options.MaskText)));
                continue;
            }

            if (complex.IsCollection)
            {
                var items = ReadCollection(entry, parent, complex, source);
                snapshot.Collections.Add(new KeyValuePair<string, List<EntitySnapshot?>?>(
                    complex.Name,
                    items is null ? null : BuildElements(items, complex, options)));
                continue;
            }

            var complexEntry = parent is null
                ? entry.ComplexProperty(complex.Property)
                : parent.ComplexProperty(complex.Property);

            if (source == SnapshotValueSource.Current && complexEntry.CurrentValue is null)
            {
                snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(complex.Name, null));
                continue;
            }

            var nested = new EntitySnapshot();
            var anyValue = false;
            foreach (var property in complex.Properties)
            {
                object? value;
                if (property.Behavior == AuditPropertyBehavior.Mask)
                {
                    value = new AuditValueMarker(options.MaskText);
                }
                else
                {
                    var propertyEntry = complexEntry.Property(property.Property);
                    value = source == SnapshotValueSource.Original
                        ? propertyEntry.OriginalValue
                        : propertyEntry.CurrentValue;
                    anyValue |= value is not null;
                }

                nested.Scalars.Add(new KeyValuePair<string, object?>(property.Name, value));
            }

            // An optional complex value that was null before the change has no original member
            // values, only nulls. Record it as null rather than as an object full of nulls.
            if (source == SnapshotValueSource.Original
                && complex.Property.IsNullable
                && !anyValue
                && complex.ComplexProperties.Count == 0)
            {
                snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(complex.Name, null));
                continue;
            }

            AppendComplex(nested, complex.ComplexProperties, entry, complexEntry, options, source, restrictTo: null);
            snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(complex.Name, nested));
        }
    }

    /// <summary>Reads a complex collection's elements, as they were or as they are now.</summary>
    private static IList? ReadCollection(
        EntityEntry entry,
        ComplexPropertyEntry? parent,
        AuditComplexPropertyPlan complex,
        SnapshotValueSource source)
    {
        try
        {
            var values = source == SnapshotValueSource.Original ? entry.OriginalValues : entry.CurrentValues;
            return values[complex.Property];
        }
        catch (InvalidOperationException) when (parent is not null)
        {
            // A collection nested inside a complex reference may not be addressable through the
            // entity's PropertyValues. The current value is still readable; the original is not, so
            // the old snapshot falls back to the current elements rather than failing the save.
            return parent.ComplexCollection(complex.Property).CurrentValue as IList;
        }
    }

    /// <summary>
    /// Snapshots complex collection elements from the CLR objects themselves. Complex types cannot
    /// have shadow properties, so every member has a CLR getter.
    /// </summary>
    private static List<EntitySnapshot?> BuildElements(IList items, AuditComplexPropertyPlan complex, AuditOptions options)
    {
        var elements = new List<EntitySnapshot?>(items.Count);
        foreach (var item in items)
        {
            elements.Add(item is null ? null : BuildFromObject(item, complex, options));
        }

        return elements;
    }

    private static EntitySnapshot BuildFromObject(object instance, AuditComplexPropertyPlan complex, AuditOptions options)
    {
        var snapshot = new EntitySnapshot();

        foreach (var property in complex.Properties)
        {
            var value = property.Behavior == AuditPropertyBehavior.Mask
                ? new AuditValueMarker(options.MaskText)
                : property.Property.GetGetter().GetClrValue(instance);

            snapshot.Scalars.Add(new KeyValuePair<string, object?>(property.Name, value));
        }

        foreach (var nested in complex.ComplexProperties)
        {
            if (nested.Masked)
            {
                snapshot.Scalars.Add(new KeyValuePair<string, object?>(nested.Name, new AuditValueMarker(options.MaskText)));
                continue;
            }

            var value = nested.Property.GetGetter().GetClrValue(instance);
            if (nested.IsCollection)
            {
                snapshot.Collections.Add(new KeyValuePair<string, List<EntitySnapshot?>?>(
                    nested.Name,
                    value is IList list ? BuildElements(list, nested, options) : null));
            }
            else
            {
                snapshot.Owned.Add(new KeyValuePair<string, EntitySnapshot?>(
                    nested.Name,
                    value is null ? null : BuildFromObject(value, nested, options)));
            }
        }

        return snapshot;
    }

    private static void AppendChangedComplex(
        List<string> changed,
        string? prefix,
        IReadOnlyList<AuditComplexPropertyPlan> plans,
        EntityEntry entry,
        ComplexPropertyEntry? parent)
    {
        foreach (var complex in plans)
        {
            var path = prefix is null ? complex.Name : $"{prefix}.{complex.Name}";

            if (complex.IsCollection)
            {
                var collectionEntry = parent is null
                    ? entry.ComplexCollection(complex.Property)
                    : parent.ComplexCollection(complex.Property);

                if (collectionEntry.IsModified)
                {
                    changed.Add(path);
                }

                continue;
            }

            var complexEntry = parent is null
                ? entry.ComplexProperty(complex.Property)
                : parent.ComplexProperty(complex.Property);

            if (complex.Masked)
            {
                // The member names are not recorded either: "this value changed" is all a masked
                // value is allowed to say.
                if (complexEntry.IsModified)
                {
                    changed.Add(path);
                }

                continue;
            }

            foreach (var property in complex.Properties)
            {
                if (complexEntry.Property(property.Property).IsModified)
                {
                    changed.Add($"{path}.{property.Name}");
                }
            }

            AppendChangedComplex(changed, path, complex.ComplexProperties, entry, complexEntry);
        }
    }

    private static bool HasChangedComplexValues(
        IReadOnlyList<AuditComplexPropertyPlan> plans,
        EntityEntry entry,
        ComplexPropertyEntry? parent)
    {
        foreach (var complex in plans)
        {
            if (complex.IsCollection)
            {
                var collectionEntry = parent is null
                    ? entry.ComplexCollection(complex.Property)
                    : parent.ComplexCollection(complex.Property);

                if (collectionEntry.IsModified)
                {
                    return true;
                }

                continue;
            }

            var complexEntry = parent is null
                ? entry.ComplexProperty(complex.Property)
                : parent.ComplexProperty(complex.Property);

            foreach (var property in complex.Property.ComplexType.GetProperties())
            {
                var propertyEntry = complexEntry.Property(property);
                if (propertyEntry.IsModified && !Equals(propertyEntry.OriginalValue, propertyEntry.CurrentValue))
                {
                    return true;
                }
            }

            if (HasChangedComplexValues(complex.ComplexProperties, entry, complexEntry))
            {
                return true;
            }
        }

        return false;
    }
}
