namespace Simform.Data.Auditing;

/// <summary>
/// The kind of change that an <see cref="AuditEntry"/> describes.
/// </summary>
/// <remarks>
/// Values are explicit and stable because they are persisted as a <c>tinyint</c> column.
/// Never renumber them.
/// </remarks>
public enum AuditAction : byte
{
    /// <summary>The entity was inserted. <see cref="AuditEntry.OldValues"/> is <see langword="null"/>.</summary>
    Added = 1,

    /// <summary>The entity was updated. Both old and new values are present.</summary>
    Modified = 2,

    /// <summary>The entity was removed. <see cref="AuditEntry.NewValues"/> is <see langword="null"/>.</summary>
    Deleted = 3,
}
