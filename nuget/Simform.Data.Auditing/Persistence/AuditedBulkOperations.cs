using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.Interception;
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
/// <b>How it works.</b> The keys of the affected rows are read first. The operation then runs in
/// chunks: each chunk's rows are loaded (their old values), deleted or updated, re-read (their new
/// values, for an update) and audited, before the next chunk is touched. Memory is therefore bounded
/// by the chunk size — at most 500 rows, fewer for wide rows — not by the size of the operation. All
/// chunks run in one transaction, so the operation and its audit records still commit or roll back
/// as a unit. That extra work is the honest price of auditing a set-based operation: teams that reach
/// for bulk operations specifically for performance can measure it and decide.
/// </para>
/// <para>
/// <b>Old values are exact, and exactly the audited rows are affected.</b> Each chunk's
/// <c>DELETE</c>/<c>UPDATE</c> matches a row only by its key <i>and</i> by the values that were just
/// read for it — its concurrency tokens if the entity has any, otherwise every audited scalar
/// column. A row that another transaction inserted, removed or changed in between therefore cannot be
/// touched: the affected count no longer matches, an <see cref="AuditConcurrencyException"/> is
/// thrown, and nothing is kept. An audit record can never describe a value the row did not hold, or
/// attribute another session's change to this caller. Changes made only inside an owned or complex
/// part of the row are covered when the entity has a concurrency token (a <c>rowversion</c> column is
/// the simplest), and not otherwise.
/// </para>
/// <para>
/// <b>Rows with unsaved edits are refused.</b> The old values must be what the database holds, so a
/// targeted row that is tracked with pending changes raises an <see cref="InvalidOperationException"/>
/// before anything is written. Save or discard those edits first. Rows that were already tracked
/// without changes are re-read from the database before they are captured, and stay tracked (and
/// current) afterwards. Unrelated pending changes in the context are left alone: the audit write
/// saves only the audit rows.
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
    /// <remarks>
    /// Costs one <c>SELECT</c> for the keys, then per chunk of up to 500 rows one <c>SELECT</c> (old
    /// values), and one <c>DELETE</c> per 50 rows.
    /// </remarks>
    /// <exception cref="AuditConcurrencyException">Another transaction changed or removed a targeted row.</exception>
    /// <exception cref="InvalidOperationException">
    /// A targeted row is tracked with unsaved changes, or the operation exceeds
    /// <see cref="AuditOptions.BulkOperationMaxRows"/>.
    /// </exception>
    public async Task<int> ExecuteDeleteAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        var plan = GetPlan<TEntity>(context);
        if (!_options.Enabled || !plan.IsAudited || AuditSuppressionScope.IsSuppressed)
        {
            return await source.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        return await RunAsync(source, context, plan, setters: null, cancellationToken).ConfigureAwait(false);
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
    /// Costs one <c>SELECT</c> for the keys, then per chunk of up to 500 rows one <c>SELECT</c> (old
    /// values) and one <c>SELECT</c> (new values), and one <c>UPDATE</c> per 50 rows. Rows the context was already tracking before
    /// the call are reloaded in place one by one, so the caller's instances stay current.
    /// </remarks>
    /// <exception cref="AuditConcurrencyException">Another transaction changed or removed a targeted row.</exception>
    /// <exception cref="InvalidOperationException">
    /// A targeted row is tracked with unsaved changes, or the operation exceeds
    /// <see cref="AuditOptions.BulkOperationMaxRows"/>.
    /// </exception>
    public async Task<int> ExecuteUpdateAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        Action<UpdateSettersBuilder<TEntity>> setters,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(setters);

        var plan = GetPlan<TEntity>(context);
        if (!_options.Enabled || !plan.IsAudited || AuditSuppressionScope.IsSuppressed)
        {
            return await source.ExecuteUpdateAsync(setters, cancellationToken).ConfigureAwait(false);
        }

        EnsureSettersLeaveKeysAlone(setters, plan.KeyProperties);
        return await RunAsync(source, context, plan, setters, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses, before anything is read or written, setters that assign a primary-key property.
    /// </summary>
    /// <remarks>
    /// The new values are read back by each row's old key. A setter that changes keys breaks that
    /// pairing, and when the new keys are a permutation of the old ones (a swap, a rotation) every
    /// old key still finds a row — a <i>different</i> row — so a check after the write cannot tell.
    /// The setters are therefore inspected first: the caller's delegate is run once against a
    /// throwaway builder (it only records expressions) and every target property is resolved.
    /// <c>BuildSettersExpression</c> is public but marked internal to EF Core, hence EF1001; the
    /// shape it returns is pinned by <c>AuditCompletenessTests</c>.
    /// </remarks>
    private static void EnsureSettersLeaveKeysAlone<TEntity>(
        Action<UpdateSettersBuilder<TEntity>> setters,
        IReadOnlyList<IProperty> keyProperties)
        where TEntity : class
    {
#pragma warning disable EF1001 // See remarks: the only way to see the setters before they run.
        var probe = new UpdateSettersBuilder<TEntity>();
        setters(probe);
        var assignments = probe.BuildSettersExpression().Expressions;
#pragma warning restore EF1001

        foreach (var assignment in assignments)
        {
            if (assignment is not NewExpression { Arguments: [var target, ..] })
            {
                continue;
            }

            var name = SetterTargetName(target);
            var key = keyProperties.FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.Ordinal));
            if (key is not null)
            {
                throw new InvalidOperationException(
                    $"An audited bulk update on {typeof(TEntity).Name} sets the key property '{key.Name}'. "
                    + "Nothing was changed: an update that changed the key of a row could not be audited, "
                    + "because each row's new values are read back by its old key. Change keys through "
                    + "SaveChanges, which audits the old row as Deleted and the new one as Added.");
            }
        }
    }

    /// <summary>
    /// The name of the top-level property a setter targets (<c>e =&gt; e.Id</c>,
    /// <c>e =&gt; (long)e.Id</c>, <c>e =&gt; EF.Property&lt;int&gt;(e, "Id")</c>), or
    /// <see langword="null"/> for a nested path such as a complex property's member, which can never
    /// be part of a primary key.
    /// </summary>
    private static string? SetterTargetName(Expression target)
    {
        while (target is UnaryExpression { NodeType: ExpressionType.Quote } quote)
        {
            target = quote.Operand;
        }

        if (target is not LambdaExpression { Parameters: [var entity] } lambda)
        {
            return null;
        }

        var body = lambda.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            body = convert.Operand;
        }

        return body switch
        {
            MemberExpression member when member.Expression == entity => member.Member.Name,
            MethodCallExpression { Method: { Name: nameof(EF.Property), DeclaringType: var type }, Arguments: [var instance, ConstantExpression { Value: string name }] }
                when type == typeof(EF) && instance == entity => name,
            _ => null,
        };
    }

    private AuditEntityPlan GetPlan<TEntity>(DbContext context) =>
        planCache.GetPlan(context.Model.FindEntityType(typeof(TEntity))
            ?? throw new AuditingConfigurationException(
                $"{typeof(TEntity).Name} is not part of the model for {context.GetType().Name}."));

    // ---------------------------------------------------------------- the operation

    private async Task<int> RunAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        AuditEntityPlan plan,
        Action<UpdateSettersBuilder<TEntity>>? setters,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var isUpdate = setters is not null;
        var lease = await transactionStrategy
            .EnsureTransactionAsync(context, cancellationToken)
            .ConfigureAwait(false);
        var wrote = false;

        try
        {
            // Instances the caller already tracks, taken before anything is loaded: they are
            // refreshed in place and stay tracked, while rows this call loads are released per chunk.
            var callerTracked = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var tracked in context.ChangeTracker.Entries<TEntity>())
            {
                callerTracked.Add(tracked.Entity);
            }

            var keys = await ReadKeysAsync(source, plan.KeyProperties, cancellationToken).ConfigureAwait(false);
            if (_options.BulkOperationMaxRows is { } maxRows && keys.Count > maxRows)
            {
                throw new InvalidOperationException(
                    $"An audited bulk operation on {typeof(TEntity).Name} would affect {keys.Count} rows, more "
                    + $"than AuditOptions.BulkOperationMaxRows ({maxRows}). Nothing was changed. Narrow the "
                    + "query, run it in several calls, or raise the limit.");
            }

            var check = ConcurrencyCheck.For(context.Model.FindEntityType(typeof(TEntity))!, plan);
            var limits = AuditColumnLimits.For(context.Model);
            var batch = NewBatch(limits, context);
            var verb = isUpdate ? "updated" : "deleted";
            var total = 0;

            for (var offset = 0; offset < keys.Count; offset += check.RowsPerChunk)
            {
                var chunkKeys = keys.GetRange(offset, Math.Min(check.RowsPerChunk, keys.Count - offset));
                var entries = await LoadAsync(source, context, plan.KeyProperties, chunkKeys, callerTracked, cancellationToken)
                    .ConfigureAwait(false);
                if (entries.Count == 0)
                {
                    // Every row of this chunk was removed after the keys were read: none is affected.
                    continue;
                }

                var before = new List<(EntitySnapshot Snapshot, string Id, string? KeyJson)>(entries.Count);
                var expected = new List<object?[]>(entries.Count);
                var entryKeys = new List<object?[]>(entries.Count);
                foreach (var entry in entries)
                {
                    expected.Add(check.ReadValues(entry));
                    entryKeys.Add(ReadKey(entry, plan.KeyProperties));
                    before.Add((
                        EntitySnapshotBuilder.Build(entry, plan, planCache, _options, SnapshotValueSource.Current),
                        AuditKeyFormatter.Format(entry, plan.KeyProperties),
                        AuditKeyFormatter.FormatJson(entry, plan.KeyProperties)));
                }

                var targets = WriteTargets(source, plan.KeyProperties, check.Properties, entryKeys, expected);
                var records = new List<AuditEntry>(entries.Count);
                var count = 0;

                if (setters is null)
                {
                    // Detach first, so the tracker does not hold rows that no longer exist.
                    foreach (var entry in entries)
                    {
                        DetachWithOwned(entry);
                    }

                    foreach (var (query, rows) in targets)
                    {
                        wrote = true;
                        var deleted = await query.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                        count += EnsureAffectedMatches(deleted, rows, verb, typeof(TEntity));
                    }

                    foreach (var (snapshot, id, keyJson) in before)
                    {
                        records.Add(CreateRecord(batch, limits, plan, AuditAction.Deleted, id, keyJson, snapshot, null));
                    }
                }
                else
                {
                    foreach (var (query, rows) in targets)
                    {
                        wrote = true;
                        var updated = await query.ExecuteUpdateAsync(setters, cancellationToken).ConfigureAwait(false);
                        count += EnsureAffectedMatches(updated, rows, verb, typeof(TEntity));
                    }

                    var refreshed = await RefreshAsync<TEntity>(context, plan, entries, callerTracked, cancellationToken)
                        .ConfigureAwait(false);

                    // Backstop for EnsureSettersLeaveKeysAlone, which refuses key setters up front. The
                    // counts matched inside the transaction, so a row the refresh cannot find by its
                    // old key is one whose key changed anyway (a setter form the check could not
                    // resolve). Its record could not be built, and committing without it would leave
                    // a change with no trace: roll back instead.
                    var missing = before.Count(b => !refreshed.ContainsKey(b.Id));
                    if (missing > 0)
                    {
                        throw new InvalidOperationException(
                            $"An audited bulk update on {typeof(TEntity).Name} changed the key of {missing} row(s), "
                            + "so their new values could not be read back and audited. Nothing was kept. An "
                            + "audited ExecuteUpdate must not set a key property; change keys through "
                            + "SaveChanges, which audits the old row as Deleted and the new one as Added.");
                    }

                    foreach (var (oldSnapshot, id, keyJson) in before)
                    {
                        var entry = refreshed[id];

                        var newSnapshot = EntitySnapshotBuilder.Build(
                            entry, plan, planCache, _options, SnapshotValueSource.Current);
                        records.Add(CreateRecord(batch, limits, plan, AuditAction.Modified, id, keyJson, oldSnapshot, newSnapshot));
                    }

                    // Rows this call loaded are released, so memory stays bounded by the chunk.
                    foreach (var entry in refreshed.Values)
                    {
                        if (!callerTracked.Contains(entry.Entity))
                        {
                            DetachWithOwned(entry);
                        }
                    }
                }

                if (records.Count > 0)
                {
                    using (AuditSinkWriteScope.Enter())
                    {
                        await sink
                            .WriteAsync(records, new AuditWriteContext(context, lease.IsTransactional), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                total += count;
            }

            await lease.CommitAsync(cancellationToken).ConfigureAwait(false);
            return total;
        }
        catch (Exception ex)
        {
            // CancellationToken.None: a cancelled caller token must not stop the rollback.
            await lease.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            // In a caller-owned transaction the rows already deleted or updated are still in it, with
            // no audit records. Roll it back too, so a caller that catches and commits cannot keep them.
            if (wrote && !lease.OwnsTransaction && lease.IsTransactional && _options.RollBackCallerTransactionOnFailure)
            {
                _ = await CallerTransaction.TryRollBackAsync(context, ex).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Reads the distinct keys of the rows the query selects, without loading the rows.</summary>
    private static async Task<List<object?[]>> ReadKeysAsync<TEntity>(
        IQueryable<TEntity> source,
        IReadOnlyList<IProperty> keyProperties,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var parameter = Expression.Parameter(typeof(TEntity), "e");
        var projection = Expression.Lambda<Func<TEntity, object?[]>>(
            Expression.NewArrayInit(
                typeof(object),
                keyProperties.Select(p => Expression.Convert(PropertyAccess(parameter, p), typeof(object)))),
            parameter);

        var rows = await source.Select(projection).ToListAsync(cancellationToken).ConfigureAwait(false);

        // A query that joins can return the same row more than once; it is affected once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<object?[]>(rows.Count);
        foreach (var row in rows)
        {
            if (seen.Add(AuditKeyFormatter.Format(keyProperties, i => row[i])))
            {
                keys.Add(row);
            }
        }

        return keys;
    }

    /// <summary>
    /// Loads one chunk of the affected rows, tracked, through the caller's query.
    /// </summary>
    /// <remarks>
    /// Tracked, not <c>AsNoTracking</c>: shadow properties only materialise into the change tracker.
    /// The catch is identity resolution — a row the context already tracks comes back as the tracked
    /// instance, with whatever the application did to it in memory. Pending edits are therefore
    /// refused, and unchanged tracked rows are re-read, so the snapshot is the database's state.
    /// </remarks>
    private static async Task<List<EntityEntry>> LoadAsync<TEntity>(
        IQueryable<TEntity> source,
        DbContext context,
        IReadOnlyList<IProperty> keyProperties,
        List<object?[]> keys,
        HashSet<object> callerTracked,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        // AsTracking: the caller's query may be AsNoTracking(), and an untracked entity has no shadow
        // property values (foreign keys, timestamps), so the value check built from them would match
        // no row and fail as a false concurrency conflict. The caller's filters are kept.
        var entities = await source
            .AsTracking()
            .Where(BuildKeyPredicate<TEntity>(keyProperties, keys))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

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

            if (callerTracked.Contains(entity))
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
    /// Re-reads one chunk after the update, keyed by canonical id. Rows the caller tracked are
    /// reloaded in place; the rest are re-queried together.
    /// </summary>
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

            toRead.Add(ReadKey(entry, plan.KeyProperties));
            DetachWithOwned(entry);
        }

        if (toRead.Count > 0)
        {
            var rows = context.Set<TEntity>().IgnoreQueryFilters().Where(BuildKeyPredicate<TEntity>(plan.KeyProperties, toRead));
            foreach (var entity in await rows.ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                var entry = context.Entry(entity);
                refreshed[AuditKeyFormatter.Format(entry, plan.KeyProperties)] = entry;
            }
        }

        return refreshed;
    }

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

    private static object?[] ReadKey(EntityEntry entry, IReadOnlyList<IProperty> keyProperties)
    {
        var key = new object?[keyProperties.Count];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = entry.Property(keyProperties[i].Name).CurrentValue;
        }

        return key;
    }

    // ---------------------------------------------------------------- predicates

    /// <summary>The most rows one chunk covers.</summary>
    private const int MaxRowsPerChunk = 500;

    /// <summary>
    /// Parameters one chunk's statement may use, leaving ample room under every provider's limit
    /// (SQL Server: 2,100) for any the caller's own query brings.
    /// </summary>
    private const int ParameterBudget = 1000;

    /// <summary>Selects one chunk by key: <c>keys.Contains(e.Id)</c>, or an OR of key matches.</summary>
    private static Expression<Func<TEntity, bool>> BuildKeyPredicate<TEntity>(
        IReadOnlyList<IProperty> keyProperties,
        List<object?[]> keys)
    {
        if (keyProperties.Count != 1)
        {
            return BuildRowPredicate<TEntity>(keyProperties, keys);
        }

        // e => values.Contains(EF.Property<TKey>(e, "Id")), with the array reached through a member
        // access so EF sends it as a parameter rather than inlining every value.
        var parameter = Expression.Parameter(typeof(TEntity), "e");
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

    /// <summary>
    /// <c>(p1 = @a AND p2 = @b ...) OR (p1 = @c AND p2 = @d ...) ...</c> — one group per row, every
    /// value a parameter, so chunks of the same size share one compiled query and one plan.
    /// </summary>
    private static Expression<Func<TEntity, bool>> BuildRowPredicate<TEntity>(
        IReadOnlyList<IProperty> properties,
        List<object?[]> rows)
    {
        var parameter = Expression.Parameter(typeof(TEntity), "e");
        var groups = new List<Expression>(rows.Count);

        foreach (var row in rows)
        {
            Expression? match = null;
            for (var p = 0; p < properties.Count; p++)
            {
                // A property read on a constant holder is the shape EF turns into a parameter on its
                // fast path; anything more elaborate (an array index, a conversion) is compiled per
                // value, which costs far more than the statement itself.
                var equal = Expression.Equal(
                    PropertyAccess(parameter, properties[p]),
                    ParameterValue(properties[p].ClrType, row[p]));
                match = match is null ? equal : Expression.AndAlso(match, equal);
            }

            groups.Add(match ?? Expression.Constant(true));
        }

        return Expression.Lambda<Func<TEntity, bool>>(Balance(groups, 0, groups.Count), parameter);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<object?, object>> HolderFactories = new();

    /// <summary><c>holder.Value</c>, typed as <paramref name="type"/>, which EF sends as a parameter.</summary>
    private static MemberExpression ParameterValue(Type type, object? value)
    {
        var factory = HolderFactories.GetOrAdd(type, static t =>
        {
            var holderType = typeof(ValueHolder<>).MakeGenericType(t);
            var argument = Expression.Parameter(typeof(object), "value");
            return Expression.Lambda<Func<object?, object>>(
                Expression.New(holderType.GetConstructor([t])!, Expression.Convert(argument, t)),
                argument).Compile();
        });

        var holder = factory(value);
        return Expression.Property(Expression.Constant(holder), nameof(ValueHolder<object>.Value));
    }

    /// <summary>ORs the groups as a balanced tree, keeping expression depth logarithmic.</summary>
    private static Expression Balance(List<Expression> groups, int start, int count) => count switch
    {
        0 => Expression.Constant(false),
        1 => groups[start],
        _ => Expression.OrElse(
            Balance(groups, start, count / 2),
            Balance(groups, start + (count / 2), count - (count / 2))),
    };

    private static MethodCallExpression PropertyAccess(ParameterExpression parameter, IProperty property) =>
        Expression.Call(
            typeof(EF),
            nameof(EF.Property),
            [property.ClrType],
            parameter,
            Expression.Constant(property.Name));

    /// <summary>Returns <paramref name="affected"/> when it equals the rows audited; throws otherwise.</summary>
    private static int EnsureAffectedMatches(int affected, int audited, string verb, Type entityType) =>
        affected == audited
            ? affected
            : throw new AuditConcurrencyException(
                $"An audited bulk operation on {entityType.Name} read and audited {audited} row(s) but "
                + $"{verb} {affected}: another transaction changed or removed some of them in between, so "
                + "the captured old values no longer describe those rows. Nothing was kept. Retry the "
                + "operation.");

    /// <summary>
    /// Rows per write statement. Each statement seeks its rows by key and then checks each against
    /// the values read for it; that check grows with rows x rows, so writes use smaller groups than
    /// reads. 50 measured fastest end to end (10, 50, 100, 167 and 333 were compared on 20,000 and
    /// 100,000 rows).
    /// </summary>
    private const int RowsPerWrite = 50;

    /// <summary>Splits one chunk into write statements, each restricted by key and by the values read.</summary>
    private static IEnumerable<(IQueryable<TEntity> Query, int Rows)> WriteTargets<TEntity>(
        IQueryable<TEntity> source,
        IReadOnlyList<IProperty> keyProperties,
        IReadOnlyList<IProperty> checkedProperties,
        List<object?[]> keys,
        List<object?[]> expected)
        where TEntity : class
    {
        for (var offset = 0; offset < keys.Count; offset += RowsPerWrite)
        {
            var count = Math.Min(RowsPerWrite, keys.Count - offset);

            // Matching on the values just read, not on the key alone, is what makes the old values
            // exact: a row changed by anyone else since then no longer matches. The key predicate
            // stands on its own so the database seeks the primary key; the value comparison is then
            // only a residual filter on those rows.
            yield return (
                source
                    .Where(BuildKeyPredicate<TEntity>(keyProperties, keys.GetRange(offset, count)))
                    .Where(BuildRowPredicate<TEntity>(checkedProperties, expected.GetRange(offset, count))),
                count);
        }
    }

    private sealed class ValueHolder<T>(T value)
    {
        public T Value { get; } = value;
    }

    /// <summary>
    /// The columns a chunk's write must still find unchanged: the key plus the concurrency tokens,
    /// or, when the entity has none, the key plus every audited scalar column that can be compared.
    /// </summary>
    private sealed class ConcurrencyCheck
    {
        private ConcurrencyCheck(IReadOnlyList<IProperty> properties)
        {
            Properties = properties;
            RowsPerChunk = Math.Clamp(ParameterBudget / Math.Max(1, properties.Count), 1, MaxRowsPerChunk);
        }

        public IReadOnlyList<IProperty> Properties { get; }

        public int RowsPerChunk { get; }

        public static ConcurrencyCheck For(IEntityType entityType, AuditEntityPlan plan)
        {
            var properties = new List<IProperty>(plan.KeyProperties);
            var tokens = entityType.GetProperties()
                .Where(p => p.IsConcurrencyToken && !p.IsPrimaryKey() && IsComparable(p))
                .ToList();

            if (tokens.Count > 0)
            {
                properties.AddRange(tokens);
            }
            else
            {
                properties.AddRange(plan.Properties
                    .Select(p => p.Property)
                    .Where(p => !p.IsPrimaryKey() && IsComparable(p)));
            }

            return new ConcurrencyCheck(properties);
        }

        public object?[] ReadValues(EntityEntry entry)
        {
            var values = new object?[Properties.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = entry.Property(Properties[i].Name).CurrentValue;
            }

            return values;
        }

        /// <summary>Types every relational provider can compare with <c>=</c>.</summary>
        private static bool IsComparable(IProperty property)
        {
            if (property.IsPrimitiveCollection)
            {
                return false;
            }

            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            return type.IsEnum
                || type.IsPrimitive
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(DateOnly)
                || type == typeof(TimeOnly)
                || type == typeof(TimeSpan)
                || type == typeof(Guid)
                || type == typeof(byte[]);
        }
    }

    // ---------------------------------------------------------------- records

    private BulkBatch NewBatch(AuditColumnLimits limits, DbContext context) => new(
        timeProvider.GetUtcNow(),
        AuditIdGenerator.Resolve(context, _options.IdGeneration),
        AuditColumnFitter.FitBatch(
            limits,
            userProvider.GetCurrentUser(),
            correlationProvider.GetCorrelationId(),
            Activity.Current?.TraceId.ToHexString(),
            _options.SourceName));

    /// <summary>What every record of one bulk call shares.</summary>
    private readonly record struct BulkBatch(DateTimeOffset Timestamp, AuditIdGeneration IdScheme, FittedBatchValues Values);

    private AuditEntry CreateRecord(
        BulkBatch bulk,
        AuditColumnLimits limits,
        AuditEntityPlan plan,
        AuditAction action,
        string entityId,
        string? entityKeyJson,
        EntitySnapshot? oldValues,
        EntitySnapshot? newValues)
    {
        var batch = bulk.Values;

        // Marks records produced by a set-based operation, which are not interceptor-captured.
        var fitted = AuditColumnFitter.FitRecord(
            limits,
            batch,
            plan.EntityTypeName,
            plan.ClrTypeName,
            entityId,
            entityKeyJson,
            new Dictionary<string, object?> { ["bulkOperation"] = true });

        return new AuditEntry
        {
            Id = AuditIdGenerator.NewId(bulk.IdScheme),
            TimestampUtc = bulk.Timestamp,
            UserId = batch.UserId,
            UserName = batch.UserName,
            TenantId = batch.TenantId,
            EntityType = fitted.EntityType,
            ClrTypeName = fitted.ClrTypeName,
            EntityId = fitted.EntityId,
            EntityKeyJson = fitted.EntityKeyJson,
            Action = action,
            OldValues = oldValues is null ? null : json.Write(oldValues, _options.MaxValueLength),
            NewValues = newValues is null ? null : json.Write(newValues, _options.MaxValueLength),
            CorrelationId = batch.CorrelationId,
            TraceId = batch.TraceId,
            Source = batch.Source,
            MetadataJson = json.WriteMetadata(fitted.Metadata!, _options.MaxValueLength),
            SchemaVersion = AuditEntry.CurrentSchemaVersion,
        };
    }
}
