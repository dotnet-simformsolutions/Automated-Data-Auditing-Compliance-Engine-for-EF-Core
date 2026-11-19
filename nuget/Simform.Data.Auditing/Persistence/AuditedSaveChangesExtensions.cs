namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// <c>SaveChanges</c> for contexts that use a retrying execution strategy.
/// </summary>
/// <remarks>
/// <para>
/// Auditing opens a transaction around each save so the audit records commit with the change they
/// describe. A retrying execution strategy (<c>EnableRetryOnFailure</c>, common on cloud SQL)
/// refuses manually opened transactions unless the whole unit of work runs inside the strategy, so
/// a plain <c>SaveChanges</c> on such a context fails with an <c>AuditingConfigurationException</c>.
/// </para>
/// <para>
/// These helpers do the wrapping: the strategy runs a transaction around
/// <c>SaveChanges(acceptAllChangesOnSuccess: false)</c>, and changes are accepted only once the
/// transaction has committed, so a retried attempt saves, and audits, the same changes again. When
/// the strategy does not retry, or a transaction is already open, they are a plain
/// <c>SaveChanges</c>.
/// </para>
/// </remarks>
public static class AuditedSaveChangesExtensions
{
    /// <summary>Saves changes inside the execution strategy, with auditing in the same transaction.</summary>
    /// <param name="context">The context to save.</param>
    /// <param name="acceptAllChangesOnSuccess">Whether to accept all changes once the save has committed.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The number of state entries written.</returns>
    public static async Task<int> SaveChangesAuditedAsync(
        this DbContext context,
        bool acceptAllChangesOnSuccess = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var strategy = context.Database.CreateExecutionStrategy();
        if (!NeedsWrapping(context, strategy.RetriesOnFailure))
        {
            return await context.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }

        var written = await strategy.ExecuteAsync(
            context,
            static async (db, ct) =>
            {
                var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var count = await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct).ConfigureAwait(false);
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return count;
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (acceptAllChangesOnSuccess)
        {
            context.ChangeTracker.AcceptAllChanges();
        }

        return written;
    }

    /// <summary>Saves changes inside the execution strategy, with auditing in the same transaction.</summary>
    /// <param name="context">The context to save.</param>
    /// <param name="acceptAllChangesOnSuccess">Whether to accept all changes once the save has committed.</param>
    /// <returns>The number of state entries written.</returns>
    public static int SaveChangesAudited(this DbContext context, bool acceptAllChangesOnSuccess = true)
    {
        ArgumentNullException.ThrowIfNull(context);

        var strategy = context.Database.CreateExecutionStrategy();
        if (!NeedsWrapping(context, strategy.RetriesOnFailure))
        {
            return context.SaveChanges(acceptAllChangesOnSuccess);
        }

        var written = strategy.Execute(
            context,
            static db =>
            {
                using var transaction = db.Database.BeginTransaction();
                var count = db.SaveChanges(acceptAllChangesOnSuccess: false);
                transaction.Commit();
                return count;
            });

        if (acceptAllChangesOnSuccess)
        {
            context.ChangeTracker.AcceptAllChanges();
        }

        return written;
    }

    private static bool NeedsWrapping(DbContext context, bool retriesOnFailure) =>
        retriesOnFailure
        && context.Database.CurrentTransaction is null
        && System.Transactions.Transaction.Current is null;
}
