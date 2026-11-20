namespace Simform.Data.Auditing;

/// <summary>
/// An immutable record of a single entity change.
/// </summary>
/// <remarks>
/// Instances are created by the auditing pipeline and are never updated or deleted by it.
/// Immutability is enforced at three levels: init-only properties here, the
/// <c>AuditImmutabilityInterceptor</c> at the EF level, and database permissions in production.
/// </remarks>
public sealed class AuditEntry
{
    /// <summary>The version of the record format that this instance was written with.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Primary key. Increases in creation order in the database's GUID sort order (<see cref="AuditOptions.IdGeneration"/>), so inserts append to the clustered index.</summary>
    public Guid Id { get; init; }

    /// <summary>When the change was saved, in UTC. Resolved once per batch from <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset TimestampUtc { get; init; }

    /// <summary>The acting user's identifier, or <see langword="null"/> when it could not be resolved.</summary>
    public string? UserId { get; init; }

    /// <summary>A display name for the acting user, when available.</summary>
    public string? UserName { get; init; }

    /// <summary>The tenant the change belongs to, for multi-tenant applications.</summary>
    public string? TenantId { get; init; }

    /// <summary>The EF Core entity type name (<c>IEntityType.Name</c>).</summary>
    public required string EntityType { get; init; }

    /// <summary>The concrete CLR type name, which disambiguates TPH hierarchies.</summary>
    public string? ClrTypeName { get; init; }

    /// <summary>
    /// The canonical primary key string. A bare value for single-property keys; for composite keys,
    /// <c>Name=Value|Name=Value</c> ordered by the key's property order.
    /// </summary>
    public required string EntityId { get; init; }

    /// <summary>The primary key as a JSON object. Populated only for composite keys.</summary>
    public string? EntityKeyJson { get; init; }

    /// <summary>What happened to the entity.</summary>
    public AuditAction Action { get; init; }

    /// <summary>State before the change, as JSON. <see langword="null"/> for <see cref="AuditAction.Added"/>.</summary>
    public string? OldValues { get; init; }

    /// <summary>State after the change, as JSON. <see langword="null"/> for <see cref="AuditAction.Deleted"/>.</summary>
    public string? NewValues { get; init; }

    /// <summary>The names of the properties that changed, as a JSON array.</summary>
    public string? ChangedColumns { get; init; }

    /// <summary>Groups every record produced by the same logical operation, typically one HTTP request.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The W3C trace identifier, which joins this record to distributed traces.</summary>
    public string? TraceId { get; init; }

    /// <summary>The application or service that produced the record.</summary>
    public string? Source { get; init; }

    /// <summary>An extensible JSON bag for enricher-supplied metadata.</summary>
    public string? MetadataJson { get; init; }

    /// <summary>The record format version, so old rows stay readable after a format change.</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
}
