using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
/// <c>AddSimformAuditing(serviceProvider)</c> on the <see cref="DbContextOptionsBuilder"/>.</para>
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
                + "Register one with AddSimformAuditing(...).WithFailureHandler<T>().");
        }
    }

    // ---------------------------------------------------------------- phase 1: capture

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (TryBeginCapture(eventData.Context, out var context, out var buffer))
        {
            buffer.Lease = _transactionStrategy.EnsureTransaction(context);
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

        if (TryBeginCapture(eventData.Context, out var context, out var buffer))
        {
            buffer.Lease = await _transactionStrategy
                .EnsureTransactionAsync(context, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }

    // ---------------------------------------------------------------- phase 2: finalize

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context;
        if (context is null || !Buffers.TryGetValue(context, out var buffer))
        {
            return result;
        }

        Buffers.Remove(context);

        var records = MaterializeRecords(buffer);
        if (records.Count == 0)
        {
            CompleteWithoutAudit(buffer);
            return result;
        }

        try
        {
            _sink.Write(records, new AuditWriteContext(context, buffer.Lease.IsTransactional));
            buffer.Lease.Commit();
            LogWritten(_logger, records.Count, buffer.CorrelationId);
        }
        catch (Exception ex) when (ShouldHandle(ex))
        {
            HandleWriteFailure(context, buffer, records, ex);
        }
        finally
        {
            buffer.Lease.Dispose();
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
        if (context is null || !Buffers.TryGetValue(context, out var buffer))
        {
            return result;
        }

        Buffers.Remove(context);

        var records = MaterializeRecords(buffer);
        if (records.Count == 0)
        {
            await CompleteWithoutAuditAsync(buffer, cancellationToken).ConfigureAwait(false);
            return result;
        }

        try
        {
            await _sink
                .WriteAsync(records, new AuditWriteContext(context, buffer.Lease.IsTransactional), cancellationToken)
                .ConfigureAwait(false);

            await buffer.Lease.CommitAsync(cancellationToken).ConfigureAwait(false);
            LogWritten(_logger, records.Count, buffer.CorrelationId);
        }
        catch (Exception ex) when (ShouldHandle(ex))
        {
            await HandleWriteFailureAsync(context, buffer, records, ex, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await buffer.Lease.DisposeAsync().ConfigureAwait(false);
        }

        return result;
    }

    // ---------------------------------------------------------------- failure path

    /// <inheritdoc />
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context;
        if (context is null || !Buffers.TryGetValue(context, out var buffer))
        {
            return;
        }

        Buffers.Remove(context);
        buffer.Lease.Rollback();
        buffer.Lease.Dispose();
    }

    /// <inheritdoc />
    public override async Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context;
        if (context is null || !Buffers.TryGetValue(context, out var buffer))
        {
            return;
        }

        Buffers.Remove(context);
        await buffer.Lease.RollbackAsync(cancellationToken).ConfigureAwait(false);
        await buffer.Lease.DisposeAsync().ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- capture

    private bool TryBeginCapture(
        DbContext? context,
        [NotNullWhen(true)] out DbContext? resolvedContext,
        [NotNullWhen(true)] out AuditCaptureBuffer? buffer)
    {
        resolvedContext = null;
        buffer = null;

        if (context is null || !_options.Enabled || AuditSuppressionScope.IsSuppressed)
        {
            return false;
        }

        var captured = Capture(context);
        if (captured.Entries.Count == 0)
        {
            // Nothing audited: no transaction, no allocation beyond the scan. A save with no audited
            // entity should be indistinguishable from having no interceptor at all.
            return false;
        }

        Buffers.AddOrUpdate(context, captured);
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

    private static bool HasReliableOriginalValues(EntityEntry entry, AuditEntityPlan plan)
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

        return false;
    }

    // ---------------------------------------------------------------- materialize

    private List<AuditEntry> MaterializeRecords(AuditCaptureBuffer buffer)
    {
        var records = new List<AuditEntry>(buffer.Entries.Count);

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

            records.Add(new AuditEntry
            {
                Id = Guid.CreateVersion7(),
                TimestampUtc = buffer.Timestamp,
                UserId = buffer.User?.UserId,
                UserName = buffer.User?.UserName,
                TenantId = buffer.User?.TenantId,
                EntityType = plan.EntityTypeName,
                ClrTypeName = plan.ClrTypeName,
                EntityId = entityId,
                EntityKeyJson = entityKeyJson,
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
                CorrelationId = buffer.CorrelationId,
                TraceId = buffer.TraceId,
                Source = _options.SourceName,
                MetadataJson = pending.Metadata is null or { Count: 0 }
                    ? null
                    : _json.WriteMetadata(pending.Metadata, _options.MaxValueLength),
                SchemaVersion = AuditEntry.CurrentSchemaVersion,
            });
        }

        return records;
    }

    // ---------------------------------------------------------------- failure handling

    private static bool ShouldHandle(Exception ex) => ex is not OperationCanceledException;

    private static void CompleteWithoutAudit(AuditCaptureBuffer buffer)
    {
        buffer.Lease.Commit();
        buffer.Lease.Dispose();
    }

    private static async ValueTask CompleteWithoutAuditAsync(
        AuditCaptureBuffer buffer,
        CancellationToken cancellationToken)
    {
        await buffer.Lease.CommitAsync(cancellationToken).ConfigureAwait(false);
        await buffer.Lease.DisposeAsync().ConfigureAwait(false);
    }

    private void HandleWriteFailure(
        DbContext context,
        AuditCaptureBuffer buffer,
        List<AuditEntry> records,
        Exception ex)
    {
        if (_options.FailureMode == AuditFailureMode.FailClosed)
        {
            LogFailedClosed(_logger, records.Count, ex);
            buffer.Lease.Rollback();
            throw new AuditWriteException(FailClosedMessage, ex);
        }

        DetachFailedRecords(context, records);
        LogFailedOpen(_logger, records.Count, ex);
        buffer.Lease.Commit();
        _failureHandler!.OnAuditFailedAsync(records, ex, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    private async ValueTask HandleWriteFailureAsync(
        DbContext context,
        AuditCaptureBuffer buffer,
        List<AuditEntry> records,
        Exception ex,
        CancellationToken cancellationToken)
    {
        if (_options.FailureMode == AuditFailureMode.FailClosed)
        {
            LogFailedClosed(_logger, records.Count, ex);
            await buffer.Lease.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw new AuditWriteException(FailClosedMessage, ex);
        }

        // Fail-open must not take the business write down with the audit write, so the failed audit
        // rows are detached and the transaction is committed rather than rolled back.
        DetachFailedRecords(context, records);
        LogFailedOpen(_logger, records.Count, ex);
        await buffer.Lease.CommitAsync(cancellationToken).ConfigureAwait(false);
        await _failureHandler!.OnAuditFailedAsync(records, ex, cancellationToken).ConfigureAwait(false);
    }

    private static void DetachFailedRecords(DbContext context, List<AuditEntry> records)
    {
        foreach (var record in records)
        {
            var entry = context.Entry(record);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private const string FailClosedMessage =
        "Audit records could not be written. The change was rolled back because auditing is "
        + "configured as fail-closed. Set AuditOptions.FailureMode to FailOpen, together with an "
        + "IAuditFailureHandler, if the application should keep serving requests instead.";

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
}
