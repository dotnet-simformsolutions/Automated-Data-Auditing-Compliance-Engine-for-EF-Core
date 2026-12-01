using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.Internal;

namespace Simform.Data.Auditing.Interception;

/// <summary>
/// Turns tracked changes into <see cref="AuditEntry"/> rows, without the application writing any
/// audit code.
/// </summary>
/// <remarks>
/// <para><b>Register this as scoped.</b> Constructing it directly and handing the instance to
/// <c>AddInterceptors</c> makes it a singleton that captures whatever scoped services it was built
/// with — so every audit row ends up attributed to the first user who hit the process. Use
/// <c>AddDataAuditing(serviceProvider)</c> on the <see cref="DbContextOptionsBuilder"/>.</para>
/// <para><b>Capture happens in two phases</b>, because neither phase alone has all the information:
/// original values only exist before the batch runs, while store-generated keys, computed columns
/// and row versions only exist after it.</para>
/// </remarks>
public sealed partial class AuditSaveChangesInterceptor : SaveChangesInterceptor
{
    // Keyed by context rather than held in a field: one context can save more than once, and per-save
    // state in a field would leak between operations.
    private static readonly ConditionalWeakTable<DbContext, AuditCaptureBuffer> Buffers = new();

    private readonly AuditOptions _options;
    private readonly AuditPlanCache _planCache;
    private readonly AuditJsonSerializer _json;
    private readonly ICurrentUserProvider _userProvider;
    private readonly ICorrelationIdProvider _correlationProvider;
    private readonly IAuditSink _sink;
    private readonly IAuditTransactionStrategy _transactionStrategy;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<IAuditMetadataEnricher> _enrichers;
    private readonly IAuditFailureHandler? _failureHandler;
    private readonly ILogger<AuditSaveChangesInterceptor> _logger;

    /// <summary>Creates the interceptor.</summary>
    /// <param name="options">The auditing options.</param>
    /// <param name="planCache">The per-entity-type plan cache.</param>
    /// <param name="json">The configured snapshot serializer.</param>
    /// <param name="userProvider">Resolves the acting user.</param>
    /// <param name="correlationProvider">Resolves the correlation identifier.</param>
    /// <param name="sink">Persists the records.</param>
    /// <param name="transactionStrategy">Makes the audit write atomic with the business write.</param>
    /// <param name="timeProvider">Supplies the timestamp, injected so tests can control it.</param>
    /// <param name="enrichers">Optional metadata enrichers.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="failureHandler">Receives records that could not be written, in fail-open mode.</param>
    public AuditSaveChangesInterceptor(
        IOptions<AuditOptions> options,
        AuditPlanCache planCache,
        AuditJsonSerializer json,
        ICurrentUserProvider userProvider,
        ICorrelationIdProvider correlationProvider,
        IAuditSink sink,
        IAuditTransactionStrategy transactionStrategy,
        TimeProvider timeProvider,
        IEnumerable<IAuditMetadataEnricher> enrichers,
        ILogger<AuditSaveChangesInterceptor> logger,
        IAuditFailureHandler? failureHandler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(enrichers);

        _options = options.Value;
        _planCache = planCache;
        _json = json;
        _userProvider = userProvider;
        _correlationProvider = correlationProvider;
        _sink = sink;
        _transactionStrategy = transactionStrategy;
        _timeProvider = timeProvider;
        _enrichers = [.. enrichers];
        _logger = logger;
        _failureHandler = failureHandler;

        if (_options.FailureMode == AuditFailureMode.FailOpen && _failureHandler is null)
        {
            throw new AuditingConfigurationException(
                "AuditFailureMode.FailOpen requires an IAuditFailureHandler to be registered. "
                + "Continuing to serve requests when the audit store is unavailable is a legitimate "
                + "choice; losing the records silently is not, so they must have somewhere to go. "
                + "Register one with AddDataAuditing(...).WithFailureHandler<T>().");
        }
    }

    // ---------------------------------------------------------------- sharing check

    private volatile bool _sharingVerified;

    /// <summary>
    /// Verifies that this instance can safely be shared by every scope, which is what happens when
    /// a context's options are built once (pooling, a singleton factory, root resolution).
    /// </summary>
    /// <exception cref="AuditingConfigurationException">
    /// A provider, enricher, sink or failure handler is not marked <see cref="AuditScopeIndependentAttribute"/>.
    /// </exception>
    internal void EnsureSafeToShare(Type? contextType)
    {
        var unsafeTypes = new List<string>();
        Check(_userProvider);
        Check(_correlationProvider);
        Check(_sink);
        Check(_failureHandler);
        foreach (var enricher in _enrichers)
        {
            Check(enricher);
        }

        if (unsafeTypes.Count > 0)
        {
            throw new AuditingConfigurationException(
                AuditingMessages.SharedInterceptorWithScopedProviders(contextType, unsafeTypes));
        }

        _sharingVerified = true;

        void Check(object? service)
        {
            if (service is not null
                && !service.GetType().IsDefined(typeof(AuditScopeIndependentAttribute), inherit: false))
            {
                unsafeTypes.Add(service.GetType().FullName ?? service.GetType().Name);
            }
        }
    }

    // ---------------------------------------------------------------- phase 1: capture

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (TryBeginCapture(eventData.Context, result.HasResult, out var context, out var buffer))
        {
            try
            {
                buffer.Lease = _transactionStrategy.EnsureTransaction(context);
            }
            catch
            {
                Abandon(context, buffer);
                throw;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (TryBeginCapture(eventData.Context, result.HasResult, out var context, out var buffer))
        {
            try
            {
                buffer.Lease = await _transactionStrategy
                    .EnsureTransactionAsync(context, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                await AbandonAsync(context, buffer).ConfigureAwait(false);
                throw;
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- phase 2: finalize

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context;
        if (context is null || !TryTakeBuffer(context, out var buffer))
        {
            return result;
        }

        var committed = false;
        Exception? writeFailure = null;
        List<AuditEntry> records = [];
        try
        {
            writeFailure = TryMaterializeRecords(context, buffer, records);

            if (writeFailure is null && records.Count > 0)
            {
                try
                {
                    using (AuditSinkWriteScope.Enter())
                    {
                        _sink.Write(records, new AuditWriteContext(context, buffer.Lease.IsTransactional));
                    }
                }
                catch (Exception ex) when (ShouldHandle(ex))
                {
                    writeFailure = ex;
                }
            }

            if (writeFailure is not null && _options.FailureMode == AuditFailureMode.FailClosed)
            {
                LogFailedClosed(_logger, records.Count, writeFailure);
                throw new AuditWriteException(FailClosed(context, buffer.Lease, writeFailure), writeFailure);
            }

            try
            {
                buffer.Lease.Commit();
                committed = true;
            }
            catch (Exception ex) when (IsFailOpenWithRecords(records) && ShouldHandle(ex))
            {
                // The commit outcome is unknown — a dropped connection can fail a commit that the
                // server completed — so the records go to the handler rather than nowhere.
                LogCommitFailedOpen(_logger, records.Count, ex);
                InvokeFailureHandler(records, ex, buffer.CorrelationId);
                throw;
            }

            if (writeFailure is not null)
            {
                LogFailedOpen(_logger, records.Count, writeFailure);
                InvokeFailureHandler(records, writeFailure, buffer.CorrelationId);
            }
            else if (records.Count > 0)
            {
                LogWritten(_logger, records.Count, buffer.CorrelationId);
            }
        }
        finally
        {
            if (!committed)
            {
                LogRollbackFailure(RollbackQuietly(buffer.Lease));
                DiscardUnpersistedChanges(buffer);
            }

            if (!committed || writeFailure is not null)
            {
                DetachRecords(context, records);
            }

            DisposeQuietly(buffer.Lease);
            context.SaveChangesFailed -= OnContextSaveChangesFailed;
        }

        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context;
        if (context is null || !TryTakeBuffer(context, out var buffer))
        {
            return result;
        }

        var committed = false;
        Exception? writeFailure = null;
        List<AuditEntry> records = [];
        try
        {
            writeFailure = TryMaterializeRecords(context, buffer, records);

            if (writeFailure is null && records.Count > 0)
            {
                try
                {
                    using (AuditSinkWriteScope.Enter())
                    {
                        await _sink
                            .WriteAsync(records, new AuditWriteContext(context, buffer.Lease.IsTransactional), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ShouldHandle(ex))
                {
                    writeFailure = ex;
                }
            }

            if (writeFailure is not null && _options.FailureMode == AuditFailureMode.FailClosed)
            {
                LogFailedClosed(_logger, records.Count, writeFailure);
                var message = await FailClosedAsync(context, buffer.Lease, writeFailure).ConfigureAwait(false);
                throw new AuditWriteException(message, writeFailure);
            }

            try
            {
                await buffer.Lease.CommitAsync(cancellationToken).ConfigureAwait(false);
                committed = true;
            }
            catch (Exception ex) when (IsFailOpenWithRecords(records) && ShouldHandle(ex))
            {
                // The commit outcome is unknown — a dropped connection can fail a commit that the
                // server completed — so the records go to the handler rather than nowhere.
                LogCommitFailedOpen(_logger, records.Count, ex);
                await InvokeFailureHandlerAsync(records, ex, buffer.CorrelationId).ConfigureAwait(false);
                throw;
            }

            if (writeFailure is not null)
            {
                // Fail-open must not take the business write down with the audit write, so the
                // transaction was committed above rather than rolled back.
                LogFailedOpen(_logger, records.Count, writeFailure);
                await InvokeFailureHandlerAsync(records, writeFailure, buffer.CorrelationId).ConfigureAwait(false);
            }
            else if (records.Count > 0)
            {
                LogWritten(_logger, records.Count, buffer.CorrelationId);
            }
        }
        finally
        {
            if (!committed)
            {
                // CancellationToken.None: the caller's token may be the reason we are here, and a
                // rollback that is itself cancelled would leave the transaction open.
                LogRollbackFailure(await RollbackQuietlyAsync(buffer.Lease).ConfigureAwait(false));
                DiscardUnpersistedChanges(buffer);
            }

            if (!committed || writeFailure is not null)
            {
                DetachRecords(context, records);
            }

            await DisposeQuietlyAsync(buffer.Lease).ConfigureAwait(false);
            context.SaveChangesFailed -= OnContextSaveChangesFailed;
        }

        return result;
    }

    // ---------------------------------------------------------------- failure path
    //
    // EF reports a failed save through three different routes, and every one of them has to release
    // the transaction opened in phase one. Missing one leaves that transaction open on the context,
    // and the next save then sees "the caller owns a transaction", writes into it, and never commits.
    //
    //   * SaveChangesFailed  — most exceptions.
    //   * SaveChangesCanceled — cancellation, which does not raise SaveChangesFailed.
    //   * DbContext.SaveChangesFailed event — DbUpdateConcurrencyException, which raises neither of
    //     the above. ThrowingConcurrencyException is not usable for this: another interceptor may
    //     suppress the exception, in which case the save carries on to SavedChanges and still needs
    //     its transaction.
    //
    // TryBeginCapture also releases any buffer still registered for the context, as a backstop.

    /// <inheritdoc />
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is { } context && TryTakeBuffer(context, out var buffer))
        {
            Abandon(context, buffer);
        }
    }

    /// <inheritdoc />
    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is { } context && TryTakeBuffer(context, out var buffer))
        {
            await AbandonAsync(context, buffer).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is { } context && TryTakeBuffer(context, out var buffer))
        {
            Abandon(context, buffer);
        }
    }

    /// <inheritdoc />
    public override async Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is { } context && TryTakeBuffer(context, out var buffer))
        {
            await AbandonAsync(context, buffer).ConfigureAwait(false);
        }
    }

    // Static so that the subscription never keeps a scoped interceptor alive through a pooled context.
    private static void OnContextSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)
    {
        if (sender is DbContext context && TryTakeBuffer(context, out var buffer))
        {
            Abandon(context, buffer);
        }
    }

    private static bool TryTakeBuffer(DbContext context, [NotNullWhen(true)] out AuditCaptureBuffer? buffer)
    {
        if (!Buffers.TryGetValue(context, out buffer))
        {
            return false;
        }

        Buffers.Remove(context);
        return true;
    }

    /// <summary>
    /// Releases a save that failed before <c>SavedChanges</c>. EF has not accepted any changes in
    /// that case, so the change tracker still agrees with the database once the transaction is
    /// rolled back.
    /// </summary>
    private static void Abandon(DbContext context, AuditCaptureBuffer buffer)
    {
        Buffers.Remove(context);
        context.SaveChangesFailed -= OnContextSaveChangesFailed;
        _ = RollbackQuietly(buffer.Lease);
        DisposeQuietly(buffer.Lease);
    }

    private static async ValueTask AbandonAsync(DbContext context, AuditCaptureBuffer buffer)
    {
        Buffers.Remove(context);
        context.SaveChangesFailed -= OnContextSaveChangesFailed;
        _ = await RollbackQuietlyAsync(buffer.Lease).ConfigureAwait(false);
        await DisposeQuietlyAsync(buffer.Lease).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- capture

    private bool TryBeginCapture(
        DbContext? context,
        bool saveAlreadySuppressed,
        [NotNullWhen(true)] out DbContext? resolvedContext,
        [NotNullWhen(true)] out AuditCaptureBuffer? buffer)
    {
        resolvedContext = null;
        buffer = null;

        if (context is null)
        {
            return false;
        }

        // A buffer still registered here belongs to an earlier save whose completion was never
        // reported. Its transaction must not be inherited by this save as if the caller owned it.
        // EnsureRunsLast below prevents the known way to get here, so say so if it happens anyway.
        if (TryTakeBuffer(context, out var stale))
        {
            LogStaleTransactionReleased(_logger, context.GetType().Name);
            Abandon(context, stale);
        }

        if (!_options.Enabled)
        {
            return false;
        }

        // An earlier interceptor has already supplied the result, so EF will not save anything.
        // Capturing would produce records for changes that never reach the database.
        if (saveAlreadySuppressed)
        {
            return false;
        }

        EnsureRunsLast(context);

        if (AuditSuppressionScope.IsSuppressed)
        {
            // Suppression is a legitimate tool for imports and migrations, but a save that skipped
            // auditing must leave a trace somewhere, or the escape hatch hides its own use.
            if (context.ChangeTracker.HasChanges())
            {
                LogSaveSuppressed(_logger, context.GetType().Name);
            }

            return false;
        }

        // A pooled context's options are built once, so this interceptor serves every request.
        // AddDataAuditing(sp) normally verifies that at configuration time; this is the backstop for
        // containers where it cannot tell a root provider from a scope.
        if (!_sharingVerified
            && context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.MaxPoolSize is not null)
        {
            EnsureSafeToShare(context.GetType());
        }

        var captured = Capture(context);
        if (captured.Entries.Count == 0)
        {
            // Nothing audited: no transaction, no allocation beyond the scan. A save with no audited
            // entity should be indistinguishable from having no interceptor at all.
            return false;
        }

        Buffers.AddOrUpdate(context, captured);
        context.SaveChangesFailed -= OnContextSaveChangesFailed;
        context.SaveChangesFailed += OnContextSaveChangesFailed;
        resolvedContext = context;
        buffer = captured;
        return true;
    }

    private AuditCaptureBuffer Capture(DbContext context)
    {
        var buffer = new AuditCaptureBuffer();

        // EF has already run DetectChanges by the time SavingChanges fires. Running it again would
        // be pure cost.
        var entries = context.ChangeTracker.Entries();
        List<EntityEntry>? ownedPending = null;
        var consumedOwned = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var entry in entries)
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            buffer.SavedEntries.Add((entry, entry.State));

            var plan = _planCache.GetPlan(entry.Metadata);
            if (!plan.IsAudited)
            {
                continue;
            }

            if (plan.IsOwned)
            {
                // Deferred: the owner may or may not also be changing, and only the owner-driven
                // walk below can tell.
                (ownedPending ??= []).Add(entry);
                continue;
            }

            var pending = CapturePending(entry, plan, consumedOwned);
            if (pending is not null)
            {
                buffer.Entries.Add(pending);
            }
        }

        if (ownedPending is not null)
        {
            CaptureUnclaimedOwned(context, buffer, ownedPending, consumedOwned);
        }

        if (buffer.Entries.Count > 0)
        {
            buffer.Timestamp = _timeProvider.GetUtcNow();
            buffer.User = _userProvider.GetCurrentUser();
            buffer.CorrelationId = _correlationProvider.GetCorrelationId();
            buffer.TraceId = Activity.Current?.TraceId.ToHexString();
        }

        return buffer;
    }

    private PendingAudit? CapturePending(
        EntityEntry entry,
        AuditEntityPlan plan,
        HashSet<object> consumedOwned,
        EntityState? stateOverride = null)
    {
        var state = stateOverride ?? entry.State;
        var action = state switch
        {
            EntityState.Added => AuditAction.Added,
            EntityState.Deleted => AuditAction.Deleted,
            _ => AuditAction.Modified,
        };

        var changed = action == AuditAction.Modified
            ? EntitySnapshotBuilder.GetChangedProperties(entry, plan, _planCache)
            : [];

        // An Update() on an unchanged graph marks entries Modified without anything actually
        // changing. Recording that is noise, not an audit trail.
        if (action == AuditAction.Modified && changed.Count == 0)
        {
            return null;
        }

        var restrictTo = action == AuditAction.Modified
            && _options.ModifiedValues == ModifiedValueCapture.ChangedOnly
                ? BuildRestrictSet(changed)
                : null;

        EntitySnapshot? oldValues = null;
        if (action is AuditAction.Modified or AuditAction.Deleted)
        {
            oldValues = EntitySnapshotBuilder.Build(
                entry,
                plan,
                _planCache,
                _options,
                SnapshotValueSource.Original,
                restrictTo,
                consumedOwned);
        }
        else
        {
            // Added entries still need their owned parts claimed, so the owner-driven walk does not
            // leave them to be picked up as separate records.
            MarkOwnedConsumed(entry, plan, consumedOwned);
        }

        Dictionary<string, object?>? metadata = null;
        if (_enrichers.Count > 0)
        {
            metadata = [];
            for (var i = 0; i < _enrichers.Count; i++)
            {
                _enrichers[i].Enrich(entry, action, metadata);
            }
        }

        if (action == AuditAction.Modified && !HasReliableOriginalValues(entry, plan))
        {
            // An attached-but-never-loaded entity has OriginalValue == CurrentValue, so the record
            // would claim "changed from X to X". Flag it rather than quietly lying.
            (metadata ??= [])["originalValuesUnavailable"] = true;
        }

        return new PendingAudit
        {
            Entry = entry,
            Plan = plan,
            Action = action,
            OldValues = oldValues,
            ChangedProperties = changed,
            // A deleted entry is detached by phase two, so its key must be read now.
            CapturedEntityId = action == AuditAction.Deleted
                ? AuditKeyFormatter.Format(entry, plan.KeyProperties)
                : null,
            CapturedEntityKeyJson = action == AuditAction.Deleted
                ? AuditKeyFormatter.FormatJson(entry, plan.KeyProperties)
                : null,
            Metadata = metadata,
        };
    }

    private void MarkOwnedConsumed(EntityEntry entry, AuditEntityPlan plan, HashSet<object> consumedOwned)
    {
        foreach (var navigation in plan.OwnedReferences)
        {
            var target = entry.Reference(navigation.Name).TargetEntry;
            if (target is not null)
            {
                consumedOwned.Add(target.Entity);
                MarkOwnedConsumed(target, _planCache.GetPlan(target.Metadata), consumedOwned);
            }
        }
    }

    /// <summary>
    /// Handles owned entries whose owner is not itself changing, which would otherwise vanish from
    /// the audit trail entirely.
    /// </summary>
    private void CaptureUnclaimedOwned(
        DbContext context,
        AuditCaptureBuffer buffer,
        List<EntityEntry> ownedEntries,
        HashSet<object> consumedOwned)
    {
        Dictionary<IEntityType, List<EntityEntry>>? byType = null;

        foreach (var owned in ownedEntries)
        {
            if (consumedOwned.Contains(owned.Entity))
            {
                continue;
            }

            var ownedPlan = _planCache.GetPlan(owned.Metadata);

            // Owned collections keep their synthetic key and are recorded in their own right.
            // Nesting them in the owner is deferred; recording them separately loses no data.
            if (_options.OwnedEntities == OwnedEntityHandling.SeparateRecords
                || ownedPlan.IsOwnedCollectionMember)
            {
                var pending = CapturePending(owned, ownedPlan, consumedOwned);
                if (pending is not null)
                {
                    buffer.Entries.Add(pending);
                }

                continue;
            }

            var owner = FindOwnerEntry(context, owned, ref byType);
            if (owner is null)
            {
                LogOwnerNotFound(_logger, owned.Metadata.Name);
                continue;
            }

            if (buffer.Entries.Exists(e => ReferenceEquals(e.Entry.Entity, owner.Entity)))
            {
                continue;
            }

            // The owner is Unchanged, but one of its parts moved, so the owner did change.
            var ownerPending = CapturePending(
                owner,
                _planCache.GetPlan(owner.Metadata),
                consumedOwned,
                EntityState.Modified);

            if (ownerPending is not null)
            {
                buffer.Entries.Add(ownerPending);
            }
        }
    }

    private static EntityEntry? FindOwnerEntry(
        DbContext context,
        EntityEntry owned,
        ref Dictionary<IEntityType, List<EntityEntry>>? byType)
    {
        var ownership = owned.Metadata.FindOwnership();
        if (ownership is null)
        {
            return null;
        }

        // Built lazily: this scan is only paid when an owned part changed while its owner did not.
        if (byType is null)
        {
            byType = [];
            foreach (var entry in context.ChangeTracker.Entries())
            {
                if (!byType.TryGetValue(entry.Metadata, out var list))
                {
                    list = [];
                    byType[entry.Metadata] = list;
                }

                list.Add(entry);
            }
        }

        if (!byType.TryGetValue(ownership.PrincipalEntityType, out var candidates))
        {
            return null;
        }

        // The owned entry's foreign key values are the owner's key values.
        foreach (var candidate in candidates)
        {
            var match = true;
            for (var i = 0; i < ownership.Properties.Count; i++)
            {
                var dependentValue = owned.Property(ownership.Properties[i].Name).CurrentValue;
                var principalValue = candidate.Property(ownership.PrincipalKey.Properties[i].Name).CurrentValue;

                if (!Equals(dependentValue, principalValue))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return candidate;
            }
        }

        return null;
    }

    private static HashSet<string> BuildRestrictSet(List<string> changed)
    {
        var set = new HashSet<string>(changed.Count, StringComparer.Ordinal);
        foreach (var name in changed)
        {
            // Nested owned paths are filtered by the owned type's own plan, not the owner's.
            var separator = name.IndexOf('.', StringComparison.Ordinal);
            set.Add(separator < 0 ? name : name[..separator]);
        }

        return set;
    }

    private bool HasReliableOriginalValues(EntityEntry entry, AuditEntityPlan plan)
    {
        // If every audited property reports the same original and current value on an entry EF
        // considers modified, the entry was almost certainly attached rather than loaded.
        foreach (var property in plan.Properties)
        {
            var propertyEntry = entry.Property(property.Name);
            if (propertyEntry.IsModified && !Equals(propertyEntry.OriginalValue, propertyEntry.CurrentValue))
            {
                return true;
            }
        }

        if (EntitySnapshotBuilder.HasChangedComplexValues(entry, plan))
        {
            return true;
        }

        // A change made only inside an owned reference leaves the owner's own columns untouched, so
        // the evidence lives on the owned entry.
        foreach (var navigation in plan.OwnedReferences)
        {
            var target = entry.Reference(navigation.Name).TargetEntry;
            if (target is null)
            {
                continue;
            }

            if (target.State is EntityState.Added or EntityState.Deleted)
            {
                // A replaced owned instance: its original values came from the database.
                return true;
            }

            var ownedPlan = _planCache.GetPlan(target.Metadata);
            if (target.State == EntityState.Modified
                && ownedPlan.IsAudited
                && HasReliableOriginalValues(target, ownedPlan))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- materialize

    /// <summary>
    /// Builds the records, reporting a failure instead of throwing it, so that a fault while
    /// building a record follows the configured failure mode exactly as a fault while writing one
    /// does. Fail-open must never lose the business write to an audit-side exception.
    /// </summary>
    /// <returns>The failure, or <see langword="null"/> when every record was built.</returns>
    private Exception? TryMaterializeRecords(DbContext context, AuditCaptureBuffer buffer, List<AuditEntry> records)
    {
        try
        {
            MaterializeRecords(context, buffer, records);
            return null;
        }
        catch (Exception ex) when (ShouldHandle(ex))
        {
            return ex;
        }
    }

    private void MaterializeRecords(DbContext context, AuditCaptureBuffer buffer, List<AuditEntry> records)
    {
        records.EnsureCapacity(buffer.Entries.Count);

        // Every bounded column is fitted to the length the model declares, so a legal business
        // value can never make the audit insert fail (and, fail-closed, take the change down too).
        var limits = AuditColumnLimits.For(context.Model);
        var batch = AuditColumnFitter.FitBatch(
            limits, buffer.User, buffer.CorrelationId, buffer.TraceId, _options.SourceName);
        var idScheme = AuditIdGenerator.Resolve(context, _options.IdGeneration);

        foreach (var pending in buffer.Entries)
        {
            var plan = pending.Plan;
            var entry = pending.Entry;

            string entityId;
            string? entityKeyJson;
            EntitySnapshot? newValues = null;

            if (pending.Action == AuditAction.Deleted)
            {
                entityId = pending.CapturedEntityId ?? string.Empty;
                entityKeyJson = pending.CapturedEntityKeyJson;
            }
            else
            {
                // Only now are identity keys, defaults, computed columns and row versions populated.
                entityId = AuditKeyFormatter.Format(entry, plan.KeyProperties);
                entityKeyJson = AuditKeyFormatter.FormatJson(entry, plan.KeyProperties);

                var restrictTo = pending.Action == AuditAction.Modified
                    && _options.ModifiedValues == ModifiedValueCapture.ChangedOnly
                        ? BuildRestrictSet([.. pending.ChangedProperties])
                        : null;

                newValues = EntitySnapshotBuilder.Build(
                    entry,
                    plan,
                    _planCache,
                    _options,
                    SnapshotValueSource.Current,
                    restrictTo);
            }

            var fitted = AuditColumnFitter.FitRecord(
                limits, batch, plan.EntityTypeName, plan.ClrTypeName, entityId, entityKeyJson, pending.Metadata);

            records.Add(new AuditEntry
            {
                Id = AuditIdGenerator.NewId(idScheme),
                TimestampUtc = buffer.Timestamp,
                UserId = batch.UserId,
                UserName = batch.UserName,
                TenantId = batch.TenantId,
                EntityType = fitted.EntityType,
                ClrTypeName = fitted.ClrTypeName,
                EntityId = fitted.EntityId,
                EntityKeyJson = fitted.EntityKeyJson,
                Action = pending.Action,
                OldValues = pending.OldValues is null
                    ? null
                    : _json.Write(pending.OldValues, _options.MaxValueLength),
                NewValues = newValues is null
                    ? null
                    : _json.Write(newValues, _options.MaxValueLength),
                ChangedColumns = pending.ChangedProperties.Count == 0
                    ? null
                    : _json.WriteNames(pending.ChangedProperties),
                CorrelationId = batch.CorrelationId,
                TraceId = batch.TraceId,
                Source = batch.Source,
                MetadataJson = fitted.Metadata is null or { Count: 0 }
                    ? null
                    : _json.WriteMetadata(fitted.Metadata, _options.MaxValueLength),
                SchemaVersion = AuditEntry.CurrentSchemaVersion,
            });
        }
    }

    // ---------------------------------------------------------------- failure handling

    private static bool ShouldHandle(Exception ex) => ex is not OperationCanceledException;

    /// <summary>
    /// Refuses a configuration where another SaveChanges interceptor runs after this one.
    /// </summary>
    /// <remarks>
    /// The transaction is opened in <c>SavingChanges</c>. EF invokes the <c>SavingChanges</c>
    /// interceptors outside the block that reports failures, so if a later one throws, neither
    /// <c>SaveChangesFailed</c> nor the <c>DbContext.SaveChangesFailed</c> event fires and the
    /// transaction stays open on the context: whatever the context does next runs inside it and is
    /// rolled back when the context is disposed or saves again. A later interceptor that suppresses
    /// the save would leave records describing changes that never happened. Both are prevented by
    /// running last, which is checked here rather than assumed.
    /// </remarks>
    private void EnsureRunsLast(DbContext context)
    {
        var interceptors = context.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (interceptors is null)
        {
            return;
        }

        var seenSelf = false;
        List<string>? later = null;
        foreach (var interceptor in interceptors)
        {
            if (ReferenceEquals(interceptor, this))
            {
                seenSelf = true;
            }
            else if (seenSelf && interceptor is ISaveChangesInterceptor)
            {
                (later ??= []).Add(interceptor.GetType().FullName ?? interceptor.GetType().Name);
            }
        }

        if (later is not null)
        {
            throw new AuditingConfigurationException(
                AuditingMessages.SaveChangesInterceptorsAfterAuditing(context.GetType(), later));
        }
    }

    // The business write has already committed when the handler runs, so nothing it throws may
    // reach the caller: a caller told "the save failed" for committed data retries and duplicates it.
    // CancellationToken.None for the same reason — the caller's token cannot un-commit anything.
#pragma warning disable CA1031 // A failure handler must never turn a committed save into a failed one.
    private void InvokeFailureHandler(List<AuditEntry> records, Exception failure, string? correlationId)
    {
        try
        {
            _failureHandler!.OnAuditFailed(records, failure);
        }
        catch (Exception ex)
        {
            LogFailureHandlerFailed(_logger, records.Count, correlationId, ex);
        }
    }

    private async ValueTask InvokeFailureHandlerAsync(List<AuditEntry> records, Exception failure, string? correlationId)
    {
        try
        {
            await _failureHandler!.OnAuditFailedAsync(records, failure, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogFailureHandlerFailed(_logger, records.Count, correlationId, ex);
        }
    }
#pragma warning restore CA1031

    private bool IsFailOpenWithRecords(List<AuditEntry> records) =>
        _options.FailureMode == AuditFailureMode.FailOpen && records.Count > 0;

    /// <summary>
    /// Detaches entries whose changes EF accepted but the database does not hold, because the
    /// transaction was rolled back after <c>SavedChanges</c> began.
    /// </summary>
    /// <remarks>
    /// An Added entity would otherwise sit in the tracker as Unchanged, a Modified one would carry
    /// values the database never received, and a later save would build on both. Detaching is the
    /// only honest repair: the next query reloads what the database actually holds. Entries still in
    /// their pre-save state — a save made with <c>acceptAllChangesOnSuccess: false</c> — are left
    /// alone, because they still describe pending changes, which is exactly what they are.
    /// </remarks>
    private static void DiscardUnpersistedChanges(AuditCaptureBuffer buffer)
    {
        foreach (var (entry, state) in buffer.SavedEntries)
        {
            if (entry.State != state && entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static Exception? RollbackQuietly(AuditTransactionLease lease)
    {
        try
        {
            lease.Rollback();
            return null;
        }
        catch (Exception ex)
        {
            // Already on a failure path: a rollback failure must not replace the original exception.
            // Disposing the transaction afterwards still releases it.
            return ex;
        }
    }

    private static async ValueTask<Exception?> RollbackQuietlyAsync(AuditTransactionLease lease)
    {
        try
        {
            await lease.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void DisposeQuietly(AuditTransactionLease lease)
    {
        try
        {
            lease.Dispose();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The connection is already gone; there is nothing left to release.
        }
    }

    private static async ValueTask DisposeQuietlyAsync(AuditTransactionLease lease)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The connection is already gone; there is nothing left to release.
        }
    }

    private void LogRollbackFailure(Exception? failure)
    {
        if (failure is not null)
        {
            LogRollbackFailed(_logger, failure);
        }
    }

    private static void DetachRecords(DbContext context, List<AuditEntry> records)
    {
        // The default sink detaches its own rows. A custom sink that tracks rows through the context
        // may not, and a row left Added would be inserted by the next save.
        foreach (var record in records)
        {
            var entry = context.Entry(record);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Prepares a fail-closed failure: when the caller owns the transaction, rolls it back (unless
    /// configured not to), and returns the message that says what happened to it.
    /// </summary>
    /// <remarks>
    /// An owned transaction is rolled back by the <c>finally</c> block. A caller-owned one already
    /// holds the business rows, and only rolling it back stops a caller that catches the exception
    /// and commits from keeping changes with no audit records.
    /// </remarks>
    private string FailClosed(DbContext context, AuditTransactionLease lease, Exception writeFailure)
    {
        if (lease.OwnsTransaction || !lease.IsTransactional)
        {
            return FailClosedMessage;
        }

        if (!_options.RollBackCallerTransactionOnFailure)
        {
            return FailClosedCallerTransactionKeptMessage;
        }

        var rolledBack = CallerTransaction.TryRollBack(context, writeFailure, out var rollbackFailure);
        LogRollbackFailure(rollbackFailure);
        return rolledBack ? FailClosedCallerTransactionRolledBackMessage : FailClosedCallerTransactionKeptMessage;
    }

    /// <inheritdoc cref="FailClosed"/>
    private async ValueTask<string> FailClosedAsync(DbContext context, AuditTransactionLease lease, Exception writeFailure)
    {
        if (lease.OwnsTransaction || !lease.IsTransactional)
        {
            return FailClosedMessage;
        }

        if (!_options.RollBackCallerTransactionOnFailure)
        {
            return FailClosedCallerTransactionKeptMessage;
        }

        var (rolledBack, rollbackFailure) = await CallerTransaction
            .TryRollBackAsync(context, writeFailure)
            .ConfigureAwait(false);
        LogRollbackFailure(rollbackFailure);
        return rolledBack ? FailClosedCallerTransactionRolledBackMessage : FailClosedCallerTransactionKeptMessage;
    }

    private const string FailClosedMessage =
        "Audit records could not be written. The change was rolled back because auditing is "
        + "configured as fail-closed. Set AuditOptions.FailureMode to FailOpen, together with an "
        + "IAuditFailureHandler, if the application should keep serving requests instead.";

    private const string FailClosedCallerTransactionRolledBackMessage =
        "Audit records could not be written. Auditing is configured as fail-closed and the save ran "
        + "inside a transaction owned by the caller, so that transaction was rolled back, including "
        + "any earlier work in it, and can no longer be committed. Start a new transaction to retry. "
        + "Set AuditOptions.FailureMode to FailOpen, together with an IAuditFailureHandler, if the "
        + "application should keep serving requests instead.";

    private const string FailClosedCallerTransactionKeptMessage =
        "Audit records could not be written. Auditing is configured as fail-closed, but the save ran "
        + "inside a transaction owned by the caller, which was NOT rolled back. Roll it back: "
        + "committing it would keep changes that have no audit records.";

    [LoggerMessage(
        EventId = 1100,
        Level = LogLevel.Debug,
        Message = "Wrote {Count} audit record(s) for correlation {CorrelationId}.")]
    private static partial void LogWritten(ILogger logger, int count, string? correlationId);

    [LoggerMessage(
        EventId = 1101,
        Level = LogLevel.Error,
        Message = "Failed to write {Count} audit record(s); rolling the change back (fail-closed).")]
    private static partial void LogFailedClosed(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        EventId = 1102,
        Level = LogLevel.Error,
        Message = "Failed to write {Count} audit record(s); the change was committed anyway "
            + "(fail-open). The records were handed to the configured failure handler.")]
    private static partial void LogFailedOpen(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        EventId = 1103,
        Level = LogLevel.Warning,
        Message = "Owned entity {EntityType} changed but its owner could not be located in the change "
            + "tracker, so the change was not audited.")]
    private static partial void LogOwnerNotFound(ILogger logger, string entityType);

    [LoggerMessage(
        EventId = 1104,
        Level = LogLevel.Error,
        Message = "Committing the change and its {Count} audit record(s) failed (fail-open); the "
            + "outcome of the commit is unknown. The records were handed to the configured failure "
            + "handler and the exception is rethrown.")]
    private static partial void LogCommitFailedOpen(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        EventId = 1105,
        Level = LogLevel.Warning,
        Message = "Rolling back the audited transaction failed. It is disposed regardless.")]
    private static partial void LogRollbackFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 1106,
        Level = LogLevel.Warning,
        Message = "Auditing was suppressed by AuditSuppressionScope for a save on {ContextType}; its "
            + "changes were not audited.")]
    private static partial void LogSaveSuppressed(ILogger logger, string contextType);

    [LoggerMessage(
        EventId = 1107,
        Level = LogLevel.Critical,
        Message = "The audit failure handler threw while handling {Count} audit record(s) for correlation "
            + "{CorrelationId}. The change itself was committed (fail-open); those records are lost.")]
    private static partial void LogFailureHandlerFailed(ILogger logger, int count, string? correlationId, Exception exception);

    [LoggerMessage(
        EventId = 1108,
        Level = LogLevel.Warning,
        Message = "A save on {ContextType} left an audit transaction open without reporting its outcome; "
            + "it was rolled back before this save. Anything the context did in between was rolled back "
            + "with it.")]
    private static partial void LogStaleTransactionReleased(ILogger logger, string contextType);
}
