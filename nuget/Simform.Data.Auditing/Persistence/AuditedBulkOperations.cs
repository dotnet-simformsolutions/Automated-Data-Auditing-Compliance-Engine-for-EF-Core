using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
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
/// <b>Exactly the audited rows are affected.</b> The operation runs against the keys that were
/// read, not against the original predicate alone, so a row inserted or changed by another
/// transaction between the read and the write can never be deleted or updated without an audit
/// record. If the number of rows affected differs from the number read, another transaction got
/// in between, and an <see cref="AuditConcurrencyException"/> is thrown and nothing is kept. For a
/// guarantee that the captured old values cannot go stale between the read and the write either,
/// run the call inside your own transaction at <c>RepeatableRead</c> or <c>Serializable</c>
/// isolation; the package uses a caller's transaction as it finds it.
/// </para>
/// <para>
/// <b>Rows with unsaved edits are refused.</b> The old values must be what the database holds, so a
/// targeted row that is tracked with pending changes raises an <see cref="InvalidOperationException"/>
/// before anything is written. Save or discard those edits first. Rows that were already tracked
/// without changes are re-read from the database before they are captured. Unrelated pending
/// changes in the context are left alone: the audit write saves only the audit rows.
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
            var affected = await ReadAffectedAsync(source, context, callerTracked: null, cancellationToken)
                .ConfigureAwait(false);
            var records = new List<AuditEntry>(affected.Count);
            var keys = new List<object?[]>(affected.Count);
            var batch = NewBatchContext();

            foreach (var entry in affected)
            {
                keys.Add(ReadKey(entry, plan));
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
            foreach (var entry in affected)
            {
                DetachWithOwned(entry);
            }

            var count = 0;
            foreach (var chunk in RestrictToKeys(source, plan.KeyProperties, keys))
            {
                count += await chunk.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            }

            EnsureAffectedMatches(count, records.Count, "deleted", typeof(TEntity));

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
            // CancellationToken.None: a cancelled caller token must not stop the rollback.
            await lease.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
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
    /// Costs one <c>SELECT</c> for the old values, then one <c>UPDATE</c> and one <c>SELECT</c> per
    /// chunk of 500 keys (50 for composite keys). Rows the context was already tracking before the
    /// call are reloaded in place one by one, so the caller's instances stay current.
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
            var callerTracked = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var affected = await ReadAffectedAsync(source, context, callerTracked, cancellationToken)
                .ConfigureAwait(false);

            var before = new List<(EntityEntry Entry, EntitySnapshot Snapshot, string Id, string? KeyJson)>(affected.Count);
            var keys = new List<object?[]>(affected.Count);
            foreach (var entry in affected)
            {
                keys.Add(ReadKey(entry, plan));
                before.Add((
                    entry,
                    EntitySnapshotBuilder.Build(entry, plan, planCache, _options, SnapshotValueSource.Current),
                    AuditKeyFormatter.Format(entry, plan.KeyProperties),
                    AuditKeyFormatter.FormatJson(entry, plan.KeyProperties)));
            }

            var count = 0;
            foreach (var chunk in RestrictToKeys(source, plan.KeyProperties, keys))
            {
                count += await chunk.ExecuteUpdateAsync(setters, cancellationToken).ConfigureAwait(false);
            }

            EnsureAffectedMatches(count, before.Count, "updated", typeof(TEntity));

            var refreshed = await RefreshAsync<TEntity>(context, plan, affected, callerTracked, cancellationToken)
                .ConfigureAwait(false);

            var records = new List<AuditEntry>(before.Count);
            var batch = NewBatchContext();

            foreach (var (_, oldSnapshot, id, keyJson) in before)
            {
                if (!refreshed.TryGetValue(id, out var entry))
                {
                    // Cannot happen once the counts matched, but a missing row is not worth a crash.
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
            // CancellationToken.None: a cancelled caller token must not stop the rollback.
            await lease.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the rows the operation will affect, so their current state can be audited.
    /// </summary>
    /// <remarks>
    /// Tracked, not <c>AsNoTracking</c>: shadow properties only materialise into the change tracker.
    /// The catch is identity resolution — a row the context already tracks comes back as the tracked
    /// instance, with whatever the application did to it in memory. Pending edits are therefore
    /// refused, and unchanged tracked rows are re-read, so the snapshot is the database's state.
    /// </remarks>
    private static async Task<List<EntityEntry>> ReadAffectedAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        HashSet<object>? callerTracked,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var alreadyTracked = callerTracked ?? new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var tracked in context.ChangeTracker.Entries<TEntity>())
        {
            alreadyTracked.Add(tracked.Entity);
        }

        var entities = await source.ToListAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<EntityEntry>(entities.Count);

        foreach (var entity in entities)
        {
            var entry = context.Entry(entity);
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                throw new InvalidOperationException(
                    $"The {entry.Metadata.DisplayName()} row with key "
                    + $"{AuditKeyFormatter.Format(entry, entry.Metadata.FindPrimaryKey()!.Properties)} is targeted "
                    + $"by an audited bulk operation but is tracked with unsaved changes ({entry.State}). "
                    + "Its audit record would describe the in-memory edits rather than what the database "
                    + "holds. Call SaveChanges, or discard the edits, before running the bulk operation.");
            }

            if (alreadyTracked.Contains(entity))
            {
                await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);
                if (entry.State == EntityState.Detached)
                {
                    // Deleted from the database since it was loaded: not a row this operation affects.
                    continue;
                }
            }

            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    /// Re-reads the rows after a set-based update, which bypassed the tracker and left every affected
    /// instance stale. Returns the fresh entries by formatted key.
    /// </summary>
    /// <remarks>
    /// Rows this operation loaded are detached and re-read in key chunks: one query per chunk, not
    /// per row. Query filters are ignored because the rows are addressed by key, and an update that
    /// moves a row out of a global filter must still be audited. Rows the caller was tracking
    /// beforehand are reloaded in place instead, because the caller holds references to them.
    /// </remarks>
    private static async Task<Dictionary<string, EntityEntry>> RefreshAsync<TEntity>(
        DbContext context,
        AuditEntityPlan plan,
        List<EntityEntry> entries,
        HashSet<object> callerTracked,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var refreshed = new Dictionary<string, EntityEntry>(entries.Count, StringComparer.Ordinal);
        var toRead = new List<object?[]>(entries.Count);

        foreach (var entry in entries)
        {
            if (callerTracked.Contains(entry.Entity))
            {
                await entry.ReloadAsync(cancellationToken).ConfigureAwait(false);
                if (entry.State != EntityState.Detached)
                {
                    refreshed[AuditKeyFormatter.Format(entry, plan.KeyProperties)] = entry;
                }

                continue;
            }

            toRead.Add(ReadKey(entry, plan));
            DetachWithOwned(entry);
        }

        var rows = context.Set<TEntity>().IgnoreQueryFilters();
        foreach (var chunk in RestrictToKeys(rows, plan.KeyProperties, toRead))
        {
            foreach (var entity in await chunk.ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                var entry = context.Entry(entity);
                refreshed[AuditKeyFormatter.Format(entry, plan.KeyProperties)] = entry;
            }
        }

        return refreshed;
    }

    /// <summary>
    /// Stops tracking an entity and the owned entities nested in it. Owned entries are tracked
    /// separately, and a stale one left behind would be returned by identity resolution on the next
    /// read in place of the database's values.
    /// </summary>
    private static void DetachWithOwned(EntityEntry entry)
    {
        foreach (var navigation in entry.Navigations)
        {
            if (navigation.Metadata is not INavigation { IsOnDependent: false } ownership
                || !ownership.ForeignKey.IsOwnership)
            {
                continue;
            }

            if (navigation is ReferenceEntry { TargetEntry: { } target })
            {
                DetachWithOwned(target);
            }
            else if (navigation is CollectionEntry { CurrentValue: { } items })
            {
                foreach (var item in items.Cast<object>().ToList())
                {
                    DetachWithOwned(entry.Context.Entry(item));
                }
            }
        }

        entry.State = EntityState.Detached;
    }

    private static object?[] ReadKey(EntityEntry entry, AuditEntityPlan plan)
    {
        var key = new object?[plan.KeyProperties.Count];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = entry.Property(plan.KeyProperties[i].Name).CurrentValue;
        }

        return key;
    }

    // Small enough to stay well inside every provider's parameter limit (SQL Server: 2,100).
    private const int SingleKeyChunkSize = 500;
    private const int CompositeKeyChunkSize = 50;

    /// <summary>
    /// Narrows the operation to the rows that were read, in chunks. The original predicate is kept
    /// as well, so a row changed so that it no longer matches is not touched either.
    /// </summary>
    private static IEnumerable<IQueryable<TEntity>> RestrictToKeys<TEntity>(
        IQueryable<TEntity> source,
        IReadOnlyList<IProperty> keyProperties,
        List<object?[]> keys)
        where TEntity : class
    {
        var chunkSize = keyProperties.Count == 1 ? SingleKeyChunkSize : CompositeKeyChunkSize;
        for (var offset = 0; offset < keys.Count; offset += chunkSize)
        {
            var chunk = keys.GetRange(offset, Math.Min(chunkSize, keys.Count - offset));
            yield return source.Where(BuildKeyPredicate<TEntity>(keyProperties, chunk));
        }
    }

    private static Expression<Func<TEntity, bool>> BuildKeyPredicate<TEntity>(
        IReadOnlyList<IProperty> keyProperties,
        List<object?[]> keys)
    {
        var parameter = Expression.Parameter(typeof(TEntity), "e");

        if (keyProperties.Count == 1)
        {
            // e => values.Contains(EF.Property<TKey>(e, "Id")), with the array reached through a
            // member access so EF sends it as a parameter rather than inlining every value.
            var keyType = keyProperties[0].ClrType;
            var values = Array.CreateInstance(keyType, keys.Count);
            for (var i = 0; i < keys.Count; i++)
            {
                values.SetValue(keys[i][0], i);
            }

            var holder = Activator.CreateInstance(typeof(ValueHolder<>).MakeGenericType(values.GetType()), values)!;
            var contains = Expression.Call(
                typeof(Enumerable),
                nameof(Enumerable.Contains),
                [keyType],
                Expression.Property(Expression.Constant(holder), nameof(ValueHolder<object>.Value)),
                PropertyAccess(parameter, keyProperties[0]));

            return Expression.Lambda<Func<TEntity, bool>>(contains, parameter);
        }

        // Composite keys: (k1 = a AND k2 = b) OR (k1 = c AND k2 = d) ...
        Expression? body = null;
        foreach (var key in keys)
        {
            Expression? match = null;
            for (var i = 0; i < keyProperties.Count; i++)
            {
                var equal = Expression.Equal(
                    PropertyAccess(parameter, keyProperties[i]),
                    Expression.Constant(key[i], keyProperties[i].ClrType));
                match = match is null ? equal : Expression.AndAlso(match, equal);
            }

            body = body is null ? match : Expression.OrElse(body, match!);
        }

        return Expression.Lambda<Func<TEntity, bool>>(body ?? Expression.Constant(false), parameter);
    }

    private static MethodCallExpression PropertyAccess(ParameterExpression parameter, IProperty property) =>
        Expression.Call(
            typeof(EF),
            nameof(EF.Property),
            [property.ClrType],
            parameter,
            Expression.Constant(property.Name));

    private static void EnsureAffectedMatches(int affected, int audited, string verb, Type entityType)
    {
        if (affected != audited)
        {
            throw new AuditConcurrencyException(
                $"An audited bulk operation on {entityType.Name} read and audited {audited} row(s) but "
                + $"{verb} {affected}: another transaction changed or removed some of them in between. "
                + "Nothing was kept. Retry the operation, or run it in a transaction at RepeatableRead "
                + "or Serializable isolation to prevent the race.");
        }
    }

    private sealed class ValueHolder<T>(T value)
    {
        public T Value { get; } = value;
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
