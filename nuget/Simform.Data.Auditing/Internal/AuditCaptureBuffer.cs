using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// One audited entry, captured before the batch runs and completed after it.
/// </summary>
/// <remarks>
/// Holding the <see cref="EntityEntry"/> is what makes the two-phase design work: store-generated
/// keys, computed columns and row versions only exist once the batch has executed, so the entry has
/// to be re-read afterwards rather than fully snapshotted up front.
/// </remarks>
internal sealed class PendingAudit
{
    /// <summary>The change tracker entry being audited.</summary>
    public required EntityEntry Entry { get; init; }

    /// <summary>The cached plan for the entry type.</summary>
    public required AuditEntityPlan Plan { get; init; }

    /// <summary>The change being recorded, snapshotted before EF resets entry states.</summary>
    public required AuditAction Action { get; init; }

    /// <summary>State before the change. <see langword="null"/> for <see cref="AuditAction.Added"/>.</summary>
    public EntitySnapshot? OldValues { get; init; }

    /// <summary>The properties EF reported as modified, captured before the flags are cleared.</summary>
    public required IReadOnlyList<string> ChangedProperties { get; init; }

    /// <summary>
    /// The key, captured in phase one. Only populated for <see cref="AuditAction.Deleted"/>, whose
    /// entry is detached by the time phase two runs.
    /// </summary>
    public string? CapturedEntityId { get; init; }

    /// <summary>The composite key JSON, captured in phase one for deletes.</summary>
    public string? CapturedEntityKeyJson { get; init; }

    /// <summary>Enricher-supplied metadata, plus any diagnostics the pipeline added.</summary>
    public Dictionary<string, object?>? Metadata { get; init; }
}

/// <summary>
/// Per-save state for one <see cref="Microsoft.EntityFrameworkCore.DbContext"/>.
/// </summary>
/// <remarks>
/// Kept off the interceptor itself. Even registered scoped, one context can save more than once, so
/// per-save state in a field would leak between operations.
/// </remarks>
internal sealed class AuditCaptureBuffer
{
    /// <summary>The entries captured in phase one.</summary>
    public List<PendingAudit> Entries { get; } = [];

    /// <summary>
    /// Every entry this save is writing, audited or not, with the state it had before the save.
    /// </summary>
    /// <remarks>
    /// Needed when the business write is rolled back after EF has already accepted the changes:
    /// those entries then claim to be saved when the database says otherwise, and have to be
    /// detached so the context stops contradicting the database.
    /// </remarks>
    public List<(EntityEntry Entry, EntityState State)> SavedEntries { get; } = [];

    /// <summary>The transaction covering this save, and who owns it.</summary>
    public AuditTransactionLease Lease { get; set; }

    /// <summary>The timestamp shared by every record in this batch.</summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>The user every record in this batch is attributed to.</summary>
    public AuditUser? User { get; set; }

    /// <summary>The correlation identifier shared by every record in this batch.</summary>
    public string? CorrelationId { get; set; }

    /// <summary>The W3C trace identifier, when one is in scope.</summary>
    public string? TraceId { get; set; }
}
