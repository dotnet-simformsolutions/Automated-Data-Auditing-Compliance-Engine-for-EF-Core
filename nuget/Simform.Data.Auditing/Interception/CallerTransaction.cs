using Microsoft.EntityFrameworkCore;

namespace Simform.Data.Auditing;

/// <summary>
/// Rolls back a transaction the caller owns, when an audit failure means the work inside it must not
/// be committed.
/// </summary>
/// <remarks>
/// Used only when the package did not open the transaction itself — an owned transaction is rolled
/// back through its <see cref="AuditTransactionLease"/>. Covers both an EF transaction
/// (<c>Database.BeginTransaction</c>) and an ambient <see cref="System.Transactions.TransactionScope"/>;
/// rolling back the latter dooms the scope, so its <c>Complete</c>/<c>Dispose</c> throws
/// <see cref="System.Transactions.TransactionAbortedException"/> instead of committing.
/// </remarks>
internal static class CallerTransaction
{
    /// <summary>Rolls back the caller's transaction, if there is one.</summary>
    /// <param name="context">The context whose transaction is rolled back.</param>
    /// <param name="cause">The audit failure, recorded on an ambient transaction's abort.</param>
    /// <param name="failure">A rollback failure, which must not replace the original exception.</param>
    /// <returns>Whether a caller-owned transaction was found and rolled back.</returns>
    public static bool TryRollBack(DbContext context, Exception cause, out Exception? failure)
    {
        failure = null;
        try
        {
            if (context.Database.CurrentTransaction is { } transaction)
            {
                transaction.Rollback();
                return true;
            }

            if (System.Transactions.Transaction.Current is { } ambient)
            {
                ambient.Rollback(cause);
                return true;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        return false;
    }

    /// <inheritdoc cref="TryRollBack"/>
    public static async ValueTask<(bool RolledBack, Exception? Failure)> TryRollBackAsync(DbContext context, Exception cause)
    {
        try
        {
            if (context.Database.CurrentTransaction is { } transaction)
            {
                // CancellationToken.None: a cancelled caller token must not stop the rollback.
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return (true, null);
            }

            if (System.Transactions.Transaction.Current is { } ambient)
            {
                ambient.Rollback(cause);
                return (true, null);
            }
        }
        catch (Exception ex)
        {
            return (false, ex);
        }

        return (false, null);
    }
}
