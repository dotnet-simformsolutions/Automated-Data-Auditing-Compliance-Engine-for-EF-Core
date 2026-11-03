using Microsoft.EntityFrameworkCore;

namespace Simform.Data.Auditing;

/// <summary>
/// Persists completed audit records.
/// </summary>
/// <remarks>
/// Called from the <c>SavedChanges</c> phase, inside the transaction that covers the business write
/// (see <see cref="IAuditTransactionStrategy"/>). A sink must not commit or roll back that
/// transaction — the interceptor owns its lifetime.
/// </remarks>
public interface IAuditSink
{
    /// <summary>Writes a batch of audit records.</summary>
    /// <param name="records">The records to persist. Never empty.</param>
    /// <param name="context">The context of the save that produced them.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    ValueTask WriteAsync(
        IReadOnlyList<AuditEntry> records,
        AuditWriteContext context,
        CancellationToken cancellationToken);

    /// <summary>Writes a batch of audit records from a synchronous save.</summary>
    /// <param name="records">The records to persist. Never empty.</param>
    /// <param name="context">The context of the save that produced them.</param>
    /// <remarks>
    /// Implemented separately rather than by blocking on <see cref="WriteAsync"/>, because callers
    /// using the synchronous <c>SaveChanges</c> overloads must still be audited and must not
    /// deadlock.
    /// </remarks>
    void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context);
}

/// <summary>
/// The context of the <c>SaveChanges</c> operation that produced a batch of audit records.
/// </summary>
/// <param name="dbContext">The <see cref="DbContext"/> whose save is being audited.</param>
/// <param name="hasTransaction">Whether the write is covered by a transaction.</param>
public sealed class AuditWriteContext(DbContext dbContext, bool hasTransaction)
{
    /// <summary>The context whose save is being audited.</summary>
    public DbContext DbContext { get; } = dbContext;

    /// <summary>
    /// Whether an open transaction covers both the business write and this audit write. When
    /// <see langword="false"/> the provider does not support transactions and atomicity is not
    /// guaranteed.
    /// </summary>
    public bool HasTransaction { get; } = hasTransaction;
}
