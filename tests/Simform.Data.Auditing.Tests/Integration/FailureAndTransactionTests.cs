using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// Fail-closed versus fail-open, transaction participation, cancellation, and immutability.
/// </summary>
/// <remarks>
/// <b>The package is fail-closed by default.</b> When the audit write fails,
/// <see cref="Fail_closed_rolls_the_business_write_back_when_the_audit_write_fails"/> is the
/// behaviour you get with no configuration: the transaction rolls back and the business write is
/// undone along with the audit write, so no un-audited data is ever left behind.
/// <see cref="AuditFailureMode.FailOpen"/> is available and tested below
/// (<see cref="Fail_open_keeps_the_business_write_and_hands_the_records_to_the_handler"/>), but it
/// is opt-in and requires a registered <see cref="IAuditFailureHandler"/> — the package refuses to
/// start otherwise (<see cref="Fail_open_without_a_handler_is_rejected_at_startup"/>). See
/// <c>docs/ARCHITECTURE.md</c> design question 13 and <c>docs/PERSISTENCE.md</c> §7 for the full
/// reasoning.
/// </remarks>
public sealed class FailureAndTransactionTests
{
    [Fact]
    public async Task Fail_closed_rolls_the_business_write_back_when_the_audit_write_fails()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailClosed,
            configureServices: services => services.AddScoped<IAuditSink, ThrowingSink>());

        await Should.ThrowAsync<AuditWriteException>(async () =>
            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "doomed" });
                await db.SaveChangesAsync();
            }));

        // The point of fail-closed: the change is gone too, so there is no un-audited data.
        var surviving = await host.InScopeAsync(db => db.Gadgets.CountAsync());
        surviving.ShouldBe(0);
    }

    [Fact]
    public async Task Fail_open_keeps_the_business_write_and_hands_the_records_to_the_handler()
    {
        var handler = new RecordingFailureHandler();

        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddScoped<IAuditSink, ThrowingSink>();
                services.AddSingleton<IAuditFailureHandler>(handler);
            });

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "survives" });
            await db.SaveChangesAsync();
        });

        var surviving = await host.InScopeAsync(db => db.Gadgets.CountAsync());
        surviving.ShouldBe(1, "fail-open must not take the business write down with the audit write");

        handler.Records.Count.ShouldBe(1);
        handler.Records[0].Action.ShouldBe(AuditAction.Added);
    }

    [Fact]
    public async Task Fail_open_without_a_handler_is_rejected_at_startup()
    {
        // Choosing to keep serving requests is legitimate; choosing to lose the records quietly is
        // not, so the misconfiguration is refused rather than silently accepted.
        var ex = await Should.ThrowAsync<AuditingConfigurationException>(async () =>
        {
            await using var host = await AuditingTestHost.CreateAsync(
                options => options.FailureMode = AuditFailureMode.FailOpen);

            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
                await db.SaveChangesAsync();
            });
        });

        ex.Message.ShouldContain("IAuditFailureHandler");
    }

    [Fact]
    public async Task The_audit_write_participates_in_the_same_transaction_as_the_business_write()
    {
        // Complements the failure-path proof above with a direct positive-path check: on a provider
        // that supports transactions, AuditWriteContext.HasTransaction is true for an ordinary,
        // successful save — the audit write and the business write are not just "both happen to
        // succeed", they are covered by one transaction, as ARCHITECTURE.md's design (question 11)
        // requires.
        var observation = new TransactionObservation();

        await using var host = await AuditingTestHost.CreateAsync(
            configureServices: services =>
            {
                services.AddSingleton(observation);
                services.AddScoped<IAuditSink, ObservingAuditSink>();
            });

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        observation.HasTransaction.ShouldBe(true);

        // And the write still landed, proving the observing sink did not just intercept and swallow.
        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_already_cancelled_token_stops_the_save_without_writing_an_audit_record()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "should-not-persist" });

            // The exception must be plain cancellation, not AuditWriteException — cancelling the
            // caller's own operation is not an audit persistence failure, and must not be reported
            // or handled as one (see AuditSaveChangesInterceptor.ShouldHandle).
            await Should.ThrowAsync<OperationCanceledException>(
                () => db.SaveChangesAsync(new CancellationToken(canceled: true)));
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_callers_cancellation_token_is_threaded_through_to_the_sink()
    {
        // A pre-cancelled token proves EF's own guard stops the call early, but does not prove the
        // package forwards the token it was given rather than substituting CancellationToken.None
        // somewhere along the way. This proves the latter directly.
        var observation = new TokenObservation();

        await using var host = await AuditingTestHost.CreateAsync(
            configureServices: services =>
            {
                services.AddSingleton(observation);
                services.AddScoped<IAuditSink, TokenRecordingSink>();
            });

        using var cts = new CancellationTokenSource();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync(cts.Token);
        });

        observation.ReceivedToken.ShouldBe(cts.Token);
    }

    [Fact]
    public async Task Audit_records_cannot_be_modified()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        await Should.ThrowAsync<AuditEntryImmutableException>(async () =>
            await host.InScopeAsync(async db =>
            {
                var record = await db.Set<AuditEntry>().FirstAsync();
                db.Entry(record).Property(r => r.UserId).CurrentValue = "tampered";
                await db.SaveChangesAsync();
            }));
    }

    [Fact]
    public async Task Audit_records_cannot_be_deleted()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        await Should.ThrowAsync<AuditEntryImmutableException>(async () =>
            await host.InScopeAsync(async db =>
            {
                var record = await db.Set<AuditEntry>().FirstAsync();
                db.Remove(record);
                await db.SaveChangesAsync();
            }));
    }

    [Fact]
    public async Task Set_based_update_and_delete_of_audit_records_are_refused()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        await Should.ThrowAsync<AuditEntryImmutableException>(async () =>
            await host.InScopeAsync(db => db.Set<AuditEntry>()
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.UserName, "tampered"))));

        await Should.ThrowAsync<AuditEntryImmutableException>(async () =>
            await host.InScopeAsync(db => db.Set<AuditEntry>().Where(a => a.UserId == "user-1").ExecuteDeleteAsync()));

        // Refused queries are not cached: the second attempt is refused too.
        await Should.ThrowAsync<AuditEntryImmutableException>(async () =>
            await host.InScopeAsync(db => db.Set<AuditEntry>().ExecuteDeleteAsync()));

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(1);
        records[0].UserName.ShouldBe("Test User");
    }

    [Fact]
    public async Task Set_based_writes_to_business_tables_are_still_allowed()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        // Reading the audit table inside the predicate does not make the statement an audit write.
        var deleted = await host.InScopeAsync(db => db.Gadgets
            .Where(g => db.Set<AuditEntry>().Any(a => a.Action == AuditAction.Added))
            .ExecuteDeleteAsync());

        deleted.ShouldBe(1);
    }

    [Fact]
    public async Task Synchronous_fail_open_hands_the_records_to_the_handler()
    {
        var handler = new RecordingFailureHandler();

        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddScoped<IAuditSink, ThrowingSink>();
                services.AddSingleton<IAuditFailureHandler>(handler);
            });

        await host.InScopeAsync(db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "survives" });
            db.SaveChanges();
            return Task.CompletedTask;
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        handler.Records.Count.ShouldBe(1);
        handler.Records[0].Action.ShouldBe(AuditAction.Added);
    }

    [Fact(Timeout = 30_000)]
    public async Task Synchronous_fail_open_does_not_deadlock_under_a_synchronization_context()
    {
        // A context that never runs posted work, like a blocked UI thread. A handler that awaits
        // without ConfigureAwait(false) would wait for it forever if it were started on this thread.
        var handler = new YieldingFailureHandler();

        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddScoped<IAuditSink, ThrowingSink>();
                services.AddSingleton<IAuditFailureHandler>(handler);
            });

        await host.InScopeAsync(db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "ui" });

            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new BlockedSynchronizationContext());
            try
            {
                db.SaveChanges();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            return Task.CompletedTask;
        });

        handler.Received.ShouldBe(1);
    }

    [Fact]
    public async Task A_synchronous_handler_override_is_used_by_synchronous_saves()
    {
        var handler = new SynchronousFailureHandler();

        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddScoped<IAuditSink, ThrowingSink>();
                services.AddSingleton<IAuditFailureHandler>(handler);
            });

        await host.InScopeAsync(db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "sync" });
            db.SaveChanges();
            return Task.CompletedTask;
        });

        handler.SyncCalls.ShouldBe(1);
        handler.AsyncCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Suppression_scope_skips_auditing()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            using (AuditSuppressionScope.Enter())
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "seeded" });
                await db.SaveChangesAsync();
            }
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Disabled_auditing_writes_nothing()
    {
        await using var host = await AuditingTestHost.CreateAsync(options => options.Enabled = false);

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Audited_bulk_delete_records_every_affected_row()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "stale-1" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "stale-2" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "keep" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var deleted = await bulk.ExecuteDeleteAsync(
                db.Gadgets.Where(g => g.Label.StartsWith("stale")), db);

            deleted.ShouldBe(2);
        });

        var records = await host.GetAuditEntriesAsync();
        var deletes = records.Where(r => r.Action == AuditAction.Deleted).ToList();

        deletes.Count.ShouldBe(2);
        deletes.ShouldAllBe(r => r.NewValues == null);
        deletes.ShouldAllBe(r => r.OldValues != null);
        deletes.ShouldAllBe(r => r.MetadataJson!.Contains("bulkOperation"));
    }

    [Fact]
    public async Task Raw_bulk_delete_produces_no_records()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "stale" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
            await db.Gadgets.Where(g => g.Label == "stale").ExecuteDeleteAsync());

        var records = await host.GetAuditEntriesAsync();

        // Documents the limitation rather than pretending it does not exist: a set-based operation
        // never reaches SaveChanges, so only the Added record from the setup survives.
        records.Count(r => r.Action == AuditAction.Deleted).ShouldBe(0);
    }

    private sealed class ThrowingSink : IAuditSink
    {
        public ValueTask WriteAsync(
            IReadOnlyList<AuditEntry> records,
            AuditWriteContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("audit store unavailable");

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context) =>
            throw new InvalidOperationException("audit store unavailable");
    }

    private sealed class RecordingFailureHandler : IAuditFailureHandler
    {
        public List<AuditEntry> Records { get; } = [];

        public ValueTask OnAuditFailedAsync(
            IReadOnlyList<AuditEntry> records,
            Exception failure,
            CancellationToken cancellationToken)
        {
            Records.AddRange(records);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class YieldingFailureHandler : IAuditFailureHandler
    {
        public int Received { get; private set; }

        public async ValueTask OnAuditFailedAsync(
            IReadOnlyList<AuditEntry> records,
            Exception failure,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            Received += records.Count;
        }
    }

    private sealed class SynchronousFailureHandler : IAuditFailureHandler
    {
        public int SyncCalls { get; private set; }

        public int AsyncCalls { get; private set; }

        public ValueTask OnAuditFailedAsync(
            IReadOnlyList<AuditEntry> records,
            Exception failure,
            CancellationToken cancellationToken)
        {
            AsyncCalls++;
            return ValueTask.CompletedTask;
        }

        public void OnAuditFailed(IReadOnlyList<AuditEntry> records, Exception failure) => SyncCalls++;
    }

    /// <summary>Drops every posted continuation, so anything that resumes on it never resumes.</summary>
    private sealed class BlockedSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    private sealed class TransactionObservation
    {
        public bool? HasTransaction { get; set; }
    }

    /// <summary>Delegates to the real sink, but first records whether a transaction covered the write.</summary>
    private sealed class ObservingAuditSink(TransactionObservation observation) : IAuditSink
    {
        private readonly DbContextAuditSink _inner = new();

        public ValueTask WriteAsync(
            IReadOnlyList<AuditEntry> records,
            AuditWriteContext context,
            CancellationToken cancellationToken)
        {
            observation.HasTransaction = context.HasTransaction;
            return _inner.WriteAsync(records, context, cancellationToken);
        }

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
        {
            observation.HasTransaction = context.HasTransaction;
            _inner.Write(records, context);
        }
    }

    private sealed class TokenObservation
    {
        public CancellationToken ReceivedToken { get; set; }
    }

    /// <summary>Delegates to the real sink, but first records the cancellation token it was given.</summary>
    private sealed class TokenRecordingSink(TokenObservation observation) : IAuditSink
    {
        private readonly DbContextAuditSink _inner = new();

        public ValueTask WriteAsync(
            IReadOnlyList<AuditEntry> records,
            AuditWriteContext context,
            CancellationToken cancellationToken)
        {
            observation.ReceivedToken = cancellationToken;
            return _inner.WriteAsync(records, context, cancellationToken);
        }

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context) =>
            _inner.Write(records, context);
    }
}
