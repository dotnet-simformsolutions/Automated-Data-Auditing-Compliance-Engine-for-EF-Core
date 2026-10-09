using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.Internal;

namespace Simform.Data.Auditing;

/// <summary>
/// Audited replacements for <c>ExecuteDeleteAsync</c> and <c>ExecuteUpdateAsync</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this type exists.</b> Set-based operations never touch the change tracker and never call
/// <c>SaveChanges</c>, so a <c>SaveChangesInterceptor</c> cannot see them. That is inherent to the
/// EF Core interceptor contract, not a gap in this package. Calling <c>ExecuteDeleteAsync</c>
/// directly on an audited entity type produces no audit records at all.
/// </para>
/// <para>
/// These methods close the gap by reading the affected rows before the operation runs. That extra
/// query is the honest price of auditing a set-based operation: teams that reach for bulk operations
/// specifically for performance can measure it and decide.
/// </para>
/// <para>
/// Resolve this from DI and call it instead of the raw EF methods:
/// <c>await bulk.ExecuteDeleteAsync(db.Orders.Where(o =&gt; o.IsStale), db, ct);</c>
/// </para>
/// </remarks>
/// <param name="options">The auditing options.</param>
/// <param name="planCache">The per-entity-type plan cache.</param>
/// <param name="json">The configured snapshot serializer.</param>
/// <param name="userProvider">Resolves the acting user.</param>
/// <param name="correlationProvider">Resolves the correlation identifier.</param>
/// <param name="sink">Persists the records.</param>
/// <param name="transactionStrategy">Makes the audit write atomic with the bulk operation.</param>
/// <param name="timeProvider">Supplies the timestamp.</param>
public sealed class AuditedBulkOperations(
    IOptions<AuditOptions> options,
    AuditPlanCache planCache,
    AuditJsonSerializer json,
    ICurrentUserProvider userProvider,
    ICorrelationIdProvider correlationProvider,
    IAuditSink sink,
    IAuditTransactionStrategy transactionStrategy,
    TimeProvider timeProvider)
{
    private readonly AuditOptions _options = options.Value;

    /// <summary>
    /// Deletes the rows matching the query and writes one audit record per deleted row.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="source">The query selecting the rows to delete.</param>
    /// <param name="context">The context the query belongs to.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The number of rows deleted.</returns>
    /// <remarks>Costs one extra <c>SELECT</c> to capture the state being destroyed.</remarks>
    public async Task<int> ExecuteDeleteAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        var plan = planCache.GetPlan(context.Model.FindEntityType(typeof(TEntity))
            ?? throw new AuditingConfigurationException(
                $"{typeof(TEntity).Name} is not part of the model for {context.GetType().Name}."));

        if (!_options.Enabled || !plan.IsAudited || AuditSuppressionScope.IsSuppressed)
        {
            return await source.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        var lease = await transactionStrategy
            .EnsureTransactionAsync(context, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Tracked, not AsNoTracking: shadow properties only materialise into the change tracker.
            var affected = await source.ToListAsync(cancellationToken).ConfigureAwait(false);
            var records = new List<AuditEntry>(affected.Count);
            var batch = NewBatchContext();

            foreach (var entity in affected)
            {
                var entry = context.Entry(entity);
                var snapshot = EntitySnapshotBuilder.Build(
                    entry, plan, planCache, _options, SnapshotValueSource.Current);

                records.Add(CreateRecord(
                    batch,
                    plan,
                    AuditAction.Deleted,
                    AuditKeyFormatter.Format(entry, plan.KeyProperties),
                    AuditKeyFormatter.FormatJson(entry, plan.KeyProperties),
                    oldValues: snapshot,
                    newValues: null,
                    changedProperties: null));
            }

            // Detach before the delete so the tracker does not hold rows that no longer exist.
            foreach (var entity in affected)
            {
                context.Entry(entity).State = EntityState.Detached;
            }

            var count = await source.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);

            if (records.Count > 0)
            {
                await sink
                    .WriteAsync(records, new AuditWriteContext(context, lease.IsTransactional), cancellationToken)
                    .ConfigureAwait(false);
            }

            await lease.CommitAsync(cancellationToken).ConfigureAwait(false);
            return count;
        }
        catch
        {
            await lease.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Updates the rows matching the query and writes one audit record per updated row.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="source">The query selecting the rows to update.</param>
    /// <param name="context">The context the query belongs to.</param>
    /// <param name="setters">The property assignments, as passed to <c>ExecuteUpdateAsync</c>.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The number of rows updated.</returns>
    /// <remarks>
    /// Costs one <c>SELECT</c> for the old values and one reload per affected row for the new
    /// values, because a set-based update leaves tracked instances stale. Suitable for moderate
    /// batches; a single set-based refresh is a planned optimisation.
    /// </remarks>
    public async Task<int> ExecuteUpdateAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        Action<UpdateSettersBuilder<TEntity>> setters,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        var plan = planCache.GetPlan(context.Model.FindEntityType(typeof(TEntity))
            ?? throw new AuditingConfigurationException(
                $"{typeof(TEntity).Name} is not part of the model for {context.GetType().Name}."));

        if (!_options.Enabled || !plan.IsAudited || AuditSuppressionScope.IsSuppressed)
        {
            return await source.ExecuteUpdateAsync(setters, cancellationToken).ConfigureAwait(false);
        }

        var lease = await transactionStrategy
            .EnsureTransactionAsync(context, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var affected = await source.ToListAsync(cancellationToken).ConfigureAwait(false);

            var before = new List<(EntityEntry Entry, EntitySnapshot Snapshot, string Id, string? KeyJson)>(affected.Count);
            foreach (var entity in affected)
            {
                var entry = context.Entry(entity);
                before.Add((
                    entry,
                    EntitySnapshotBuilder.Build(entry, plan, planCache, _options, SnapshotValueSource.Current),
                    AuditKeyFormatter.Format(entry, plan.KeyProperties),
                    AuditKeyFormatter.FormatJson(entry, plan.KeyProperties)));
            }

            var count = await source.ExecuteUpdateAsync(setters, cancellationToken).ConfigureAwait(false);

            var records = new List<AuditEntry>(before.Count);
            var batch = NewBatchContext();

            foreach (var (entry, oldSnapshot, id, keyJson) in before)
            {
                // The set-based update bypassed the tracker, so the instance is stale.
                await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);

                if (entry.State == EntityState.Detached)
                {
                    // The row disappeared between the read and the update.
                    continue;
                }

                var newSnapshot = EntitySnapshotBuilder.Build(
                    entry, plan, planCache, _options, SnapshotValueSource.Current);

                records.Add(CreateRecord(
                    batch, plan, AuditAction.Modified, id, keyJson, oldSnapshot, newSnapshot, null));
            }

            if (records.Count > 0)
            {
                await sink
                    .WriteAsync(records, new AuditWriteContext(context, lease.IsTransactional), cancellationToken)
                    .ConfigureAwait(false);
            }

            await lease.CommitAsync(cancellationToken).ConfigureAwait(false);
            return count;
        }
        catch
        {
            await lease.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private BatchContext NewBatchContext() => new(
        timeProvider.GetUtcNow(),
        userProvider.GetCurrentUser(),
        correlationProvider.GetCorrelationId(),
        Activity.Current?.TraceId.ToHexString());

    private AuditEntry CreateRecord(
        BatchContext batch,
        AuditEntityPlan plan,
        AuditAction action,
        string entityId,
        string? entityKeyJson,
        EntitySnapshot? oldValues,
        EntitySnapshot? newValues,
        IReadOnlyList<string>? changedProperties) => new()
        {
            Id = Guid.CreateVersion7(),
            TimestampUtc = batch.Timestamp,
            UserId = batch.User?.UserId,
            UserName = batch.User?.UserName,
            TenantId = batch.User?.TenantId,
            EntityType = plan.EntityTypeName,
            ClrTypeName = plan.ClrTypeName,
            EntityId = entityId,
            EntityKeyJson = entityKeyJson,
            Action = action,
            OldValues = oldValues is null ? null : json.Write(oldValues, _options.MaxValueLength),
            NewValues = newValues is null ? null : json.Write(newValues, _options.MaxValueLength),
            ChangedColumns = changedProperties is null or { Count: 0 }
                ? null
                : json.WriteNames(changedProperties),
            CorrelationId = batch.CorrelationId,
            TraceId = batch.TraceId,
            Source = _options.SourceName,
            MetadataJson = BulkMetadata,
            SchemaVersion = AuditEntry.CurrentSchemaVersion,
        };

    // Marks records produced by a set-based operation, which are not interceptor-captured.
    private const string BulkMetadata = """{"bulkOperation":true}""";

    private readonly record struct BatchContext(
        DateTimeOffset Timestamp,
        AuditUser? User,
        string CorrelationId,
        string? TraceId);
}
