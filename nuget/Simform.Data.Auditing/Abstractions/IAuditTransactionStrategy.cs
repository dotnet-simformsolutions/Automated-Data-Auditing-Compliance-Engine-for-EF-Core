using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Simform.Data.Auditing;

/// <summary>
/// Decides how the audit write is made atomic with the business write.
/// </summary>
/// <remarks>
/// <para>
/// This exists because of a subtlety in the EF Core interceptor contract: EF opens an implicit
/// transaction, executes the batch, <em>commits</em>, and only then raises <c>SavedChanges</c>. Audit
/// rows written at that point are therefore in a different transaction from the change they
/// describe, and a crash in between loses the audit row while keeping the data change.
/// </para>
/// <para>
/// The fix is to ensure a transaction is open <em>before</em> EF starts, during <c>SavingChanges</c>,
/// so that EF enlists in it and it is still open during <c>SavedChanges</c>.
/// </para>
/// </remarks>
public interface IAuditTransactionStrategy
{
    /// <summary>
    /// Ensures a transaction covers the save, opening one if the caller has not.
    /// </summary>
    /// <param name="context">The context about to save.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>
    /// A lease describing what was done. If the caller already owns a transaction, the lease owns
    /// nothing and the caller keeps control of commit and rollback.
    /// </returns>
    ValueTask<AuditTransactionLease> EnsureTransactionAsync(
        DbContext context,
        CancellationToken cancellationToken);

    /// <summary>Ensures a transaction covers a synchronous save, opening one if the caller has not.</summary>
    /// <param name="context">The context about to save.</param>
    /// <returns>A lease describing what was done.</returns>
    AuditTransactionLease EnsureTransaction(DbContext context);
}

/// <summary>
/// Describes the transaction covering an audited save, and who is responsible for completing it.
/// </summary>
public readonly struct AuditTransactionLease : IEquatable<AuditTransactionLease>
{
    private readonly IDbContextTransaction? _owned;

    /// <summary>Creates a lease over a transaction this package opened and must complete.</summary>
    /// <param name="owned">The transaction that was opened.</param>
    public AuditTransactionLease(IDbContextTransaction owned) => _owned = owned;

    /// <summary>Creates a lease that owns nothing, for a caller-owned or absent transaction.</summary>
    /// <param name="hasAmbientTransaction">Whether some transaction is nevertheless in force.</param>
    public AuditTransactionLease(bool hasAmbientTransaction)
    {
        _owned = null;
        HasAmbientTransaction = hasAmbientTransaction;
    }

    /// <summary>Whether this lease must commit or roll back the transaction itself.</summary>
    public bool OwnsTransaction => _owned is not null;

    /// <summary>Whether a transaction covers the save, whoever owns it.</summary>
    public bool HasAmbientTransaction { get; } = true;

    /// <summary>Whether any transaction is in force, owned or not.</summary>
    public bool IsTransactional => OwnsTransaction || HasAmbientTransaction;

    /// <summary>Commits, if this lease owns the transaction. Otherwise does nothing.</summary>
    public void Commit() => _owned?.Commit();

    /// <summary>Rolls back, if this lease owns the transaction. Otherwise does nothing.</summary>
    public void Rollback() => _owned?.Rollback();

    /// <summary>Disposes the transaction, if this lease owns it.</summary>
    public void Dispose() => _owned?.Dispose();

    /// <summary>Commits, if this lease owns the transaction. Otherwise does nothing.</summary>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    public async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        if (_owned is not null)
        {
            await _owned.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Rolls back, if this lease owns the transaction. Otherwise does nothing.</summary>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    public async ValueTask RollbackAsync(CancellationToken cancellationToken)
    {
        if (_owned is not null)
        {
            await _owned.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Disposes the transaction, if this lease owns it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_owned is not null)
        {
            await _owned.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public bool Equals(AuditTransactionLease other) =>
        ReferenceEquals(_owned, other._owned) && HasAmbientTransaction == other.HasAmbientTransaction;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AuditTransactionLease other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_owned, HasAmbientTransaction);

    /// <summary>Compares two leases.</summary>
    /// <param name="left">The first lease.</param>
    /// <param name="right">The second lease.</param>
    public static bool operator ==(AuditTransactionLease left, AuditTransactionLease right) => left.Equals(right);

    /// <summary>Compares two leases.</summary>
    /// <param name="left">The first lease.</param>
    /// <param name="right">The second lease.</param>
    public static bool operator !=(AuditTransactionLease left, AuditTransactionLease right) => !left.Equals(right);
}
