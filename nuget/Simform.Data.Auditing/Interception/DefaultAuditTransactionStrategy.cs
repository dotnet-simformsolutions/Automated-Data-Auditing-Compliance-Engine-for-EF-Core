using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Simform.Data.Auditing;

/// <summary>
/// Opens a transaction for the save when the caller has not, so that the audit write in
/// <c>SavedChanges</c> is atomic with the business write.
/// </summary>
/// <param name="logger">The logger used for degradation warnings.</param>
public sealed partial class DefaultAuditTransactionStrategy(ILogger<DefaultAuditTransactionStrategy> logger)
    : IAuditTransactionStrategy
{
    private int _degradationLogged;

    /// <inheritdoc />
    public async ValueTask<AuditTransactionLease> EnsureTransactionAsync(
        DbContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The caller already owns a transaction: write into it, but leave commit to them.
        if (context.Database.CurrentTransaction is not null)
        {
            return new AuditTransactionLease(hasAmbientTransaction: true);
        }

        // An ambient TransactionScope covers the save just as well.
        if (System.Transactions.Transaction.Current is not null)
        {
            return new AuditTransactionLease(hasAmbientTransaction: true);
        }

        // A retrying execution strategy forbids manually-opened transactions unless the whole unit
        // of work is wrapped. Say so clearly rather than letting EF throw from further down.
        var strategy = context.Database.CreateExecutionStrategy();
        if (strategy.RetriesOnFailure)
        {
            throw new AuditingConfigurationException(RetryStrategyMessage);
        }

        try
        {
            var transaction = await context.Database
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            return new AuditTransactionLease(transaction);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // Non-transactional providers degrade rather than crash. Logged once per strategy
            // instance so a chatty workload does not flood the log.
            if (Interlocked.Exchange(ref _degradationLogged, 1) == 0)
            {
                LogTransactionsUnsupported(logger, context.Database.ProviderName ?? "unknown", ex);
            }

            return new AuditTransactionLease(hasAmbientTransaction: false);
        }
    }

    /// <inheritdoc />
    public AuditTransactionLease EnsureTransaction(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Database.CurrentTransaction is not null
            || System.Transactions.Transaction.Current is not null)
        {
            return new AuditTransactionLease(hasAmbientTransaction: true);
        }

        if (context.Database.CreateExecutionStrategy().RetriesOnFailure)
        {
            throw new AuditingConfigurationException(RetryStrategyMessage);
        }

        try
        {
            return new AuditTransactionLease(context.Database.BeginTransaction());
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            if (Interlocked.Exchange(ref _degradationLogged, 1) == 0)
            {
                LogTransactionsUnsupported(logger, context.Database.ProviderName ?? "unknown", ex);
            }

            return new AuditTransactionLease(hasAmbientTransaction: false);
        }
    }

    private const string RetryStrategyMessage =
        "Auditing needs to open a transaction so that audit records are written atomically with the "
        + "change they describe, but this DbContext uses a retrying execution strategy, which does "
        + "not allow manually-opened transactions. Call context.SaveChangesAuditedAsync() (or "
        + "SaveChangesAudited()) instead of SaveChanges, which runs the save inside the strategy; or "
        + "wrap the unit of work in context.Database.CreateExecutionStrategy().ExecuteAsync(...) and "
        + "begin the transaction yourself.";

    [LoggerMessage(
        EventId = 1010,
        Level = LogLevel.Warning,
        Message = "Provider {Provider} does not support transactions, so audit records are not written "
            + "atomically with the changes they describe. A failure between the two writes can leave "
            + "an audit gap.")]
    private static partial void LogTransactionsUnsupported(ILogger logger, string provider, Exception exception);
}
