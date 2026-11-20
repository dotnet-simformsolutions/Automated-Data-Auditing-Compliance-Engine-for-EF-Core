namespace Simform.Data.Auditing;

/// <summary>What the package does when audit records cannot be persisted.</summary>
public enum AuditFailureMode
{
    /// <summary>
    /// Roll the transaction back and rethrow, so the business write is undone. The default.
    /// </summary>
    /// <remarks>
    /// A missing audit row is a compliance gap that surfaces months later, when nobody can
    /// reconstruct what happened. A failed request surfaces in seconds and gets fixed.
    /// </remarks>
    FailClosed = 0,

    /// <summary>
    /// Commit the business write, discard the audit records, and hand them to a registered
    /// <see cref="IAuditFailureHandler"/>. Requires such a handler to be registered.
    /// </summary>
    FailOpen = 1,
}

/// <summary>Whether entities are audited by default.</summary>
public enum AuditCaptureMode
{
    /// <summary>
    /// Audit everything except what is explicitly excluded. Convenient, but fails open when
    /// somebody adds a new sensitive column.
    /// </summary>
    OptOut = 0,

    /// <summary>
    /// Audit nothing unless explicitly marked with <see cref="AuditedAttribute"/> or configured in
    /// the model. Fails closed; appropriate for high-sensitivity domains.
    /// </summary>
    OptIn = 1,
}

/// <summary>How much of a modified entity is captured.</summary>
public enum ModifiedValueCapture
{
    /// <summary>
    /// Capture only the properties EF reports as modified, plus the primary key. The default, and
    /// on wide tables the single biggest reduction in both CPU and stored bytes.
    /// </summary>
    ChangedOnly = 0,

    /// <summary>Capture every audited property, whether it changed or not.</summary>
    AllProperties = 1,
}

/// <summary>How entries for owned types are turned into audit records.</summary>
public enum OwnedEntityHandling
{
    /// <summary>
    /// Fold the owned entity into its owner snapshot as a nested JSON object. The default, and the
    /// only option that produces records a human would recognise.
    /// </summary>
    NestInOwner = 0,

    /// <summary>Emit a separate audit record per owned entry, keyed by its synthetic key.</summary>
    SeparateRecords = 1,

    /// <summary>Do not audit owned entities at all.</summary>
    Ignore = 2,
}

/// <summary>How <see cref="AuditEntry.Id"/> values are generated.</summary>
public enum AuditIdGeneration
{
    /// <summary>
    /// <see cref="SqlServerSequential"/> when the context uses the SQL Server provider, otherwise
    /// <see cref="Version7"/>.
    /// </summary>
    Automatic = 0,

    /// <summary>
    /// RFC 9562 version 7 GUIDs with a monotonic counter in the 12 <c>rand_a</c> bits, so ids created
    /// in the same millisecond still increase. Sequential for databases that compare a GUID byte by
    /// byte from the start, or as text: PostgreSQL <c>uuid</c>, SQLite, MySQL.
    /// </summary>
    Version7 = 1,

    /// <summary>
    /// Sequential in SQL Server's <c>uniqueidentifier</c> sort order, which compares bytes 10-15
    /// first. The same layout as EF Core's <c>SequentialGuidValueGenerator</c>: a per-process
    /// counter seeded from the clock in the bytes SQL Server compares first, random bytes elsewhere.
    /// A version 7 GUID is random in exactly those bytes, so on SQL Server it fragments a clustered
    /// key almost completely.
    /// </summary>
    SqlServerSequential = 2,
}

/// <summary>What happens to the value of a property classified as sensitive.</summary>
public enum SensitiveValueBehavior
{
    /// <summary>
    /// Replace the value with a mask, keeping the property in the snapshot. The default, because
    /// omitting makes a changed password indistinguishable from an unchanged one — precisely the
    /// event a security audit needs to see.
    /// </summary>
    Mask = 0,

    /// <summary>Drop the property entirely, for cases where even its presence is sensitive.</summary>
    Omit = 1,
}

/// <summary>How a property is treated when building a snapshot.</summary>
public enum AuditPropertyBehavior
{
    /// <summary>Capture the value.</summary>
    Include = 0,

    /// <summary>Capture the property name with a masked value.</summary>
    Mask = 1,

    /// <summary>Leave the property out of the snapshot entirely.</summary>
    Omit = 2,
}
