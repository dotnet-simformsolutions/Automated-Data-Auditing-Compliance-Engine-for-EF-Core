using Microsoft.EntityFrameworkCore.Metadata;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// The precomputed decision about how one entity type is audited.
/// </summary>
/// <remarks>
/// Building this is the expensive part of auditing — it walks every property, consults the
/// sensitivity policy, and resolves owned navigations. It is computed once per
/// <see cref="IEntityType"/> and cached, so the save path costs one dictionary lookup.
/// </remarks>
internal sealed class AuditEntityPlan
{
    /// <summary>A shared plan for entity types that are not audited at all.</summary>
    public static readonly AuditEntityPlan Excluded = new()
    {
        IsAudited = false,
        KeyProperties = [],
        Properties = [],
        ComplexProperties = [],
        OwnedReferences = [],
    };

    /// <summary>Whether entries of this type produce audit records.</summary>
    public required bool IsAudited { get; init; }

    /// <summary>The primary key properties, in key order. Empty for keyless types.</summary>
    public required IReadOnlyList<IProperty> KeyProperties { get; init; }

    /// <summary>The properties to capture, with their sensitivity decision already made.</summary>
    public required IReadOnlyList<AuditPropertyPlan> Properties { get; init; }

    /// <summary>
    /// Complex properties (EF Core complex types), folded into this entity's snapshot as nested
    /// objects, or arrays of objects for complex collections.
    /// </summary>
    public required IReadOnlyList<AuditComplexPropertyPlan> ComplexProperties { get; init; }

    /// <summary>Owned reference navigations to fold into this entity snapshot.</summary>
    public required IReadOnlyList<INavigation> OwnedReferences { get; init; }

    /// <summary>Whether this entity type is itself owned by another.</summary>
    public bool IsOwned { get; init; }

    /// <summary>
    /// Whether this owned type belongs to a collection navigation. Owned collections are not nested
    /// in the owner in this release and fall back to separate records.
    /// </summary>
    public bool IsOwnedCollectionMember { get; init; }

    /// <summary>The entity type name, cached to avoid repeated metadata access.</summary>
    public string EntityTypeName { get; init; } = string.Empty;

    /// <summary>The concrete CLR type name, which disambiguates TPH hierarchies.</summary>
    public string? ClrTypeName { get; init; }
}

/// <summary>One property inside an <see cref="AuditEntityPlan"/>.</summary>
/// <param name="Property">The EF property.</param>
/// <param name="Name">The property name, cached.</param>
/// <param name="Behavior">Whether to capture the value or mask it. Omitted properties are not listed.</param>
internal sealed record AuditPropertyPlan(IProperty Property, string Name, AuditPropertyBehavior Behavior);

/// <summary>One complex property inside an <see cref="AuditEntityPlan"/>, or nested in another.</summary>
/// <param name="Property">The EF complex property.</param>
/// <param name="Name">The property name, cached.</param>
/// <param name="Masked">
/// Whether the whole complex value is replaced by the mask. The members are then not read at all.
/// </param>
/// <param name="Properties">The scalar members of the complex type to capture.</param>
/// <param name="ComplexProperties">Complex properties nested inside this one.</param>
internal sealed record AuditComplexPropertyPlan(
    IComplexProperty Property,
    string Name,
    bool Masked,
    IReadOnlyList<AuditPropertyPlan> Properties,
    IReadOnlyList<AuditComplexPropertyPlan> ComplexProperties)
{
    /// <summary>Whether this is a complex collection rather than a single complex value.</summary>
    public bool IsCollection => Property.IsCollection;
}
