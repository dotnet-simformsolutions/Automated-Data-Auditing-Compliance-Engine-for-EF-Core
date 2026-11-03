using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Simform.Data.Auditing;

/// <summary>
/// Adds application-specific metadata to an audit record before it is persisted.
/// </summary>
/// <remarks>
/// All registered enrichers run for every audited entry, so implementations must be cheap and must
/// not perform I/O. Values land in <see cref="AuditEntry.MetadataJson"/>.
/// </remarks>
public interface IAuditMetadataEnricher
{
    /// <summary>Adds metadata for one audited entry.</summary>
    /// <param name="entry">The change tracker entry being audited.</param>
    /// <param name="action">The change being recorded.</param>
    /// <param name="metadata">The bag to add to. Later enrichers overwrite earlier keys.</param>
    void Enrich(EntityEntry entry, AuditAction action, IDictionary<string, object?> metadata);
}
