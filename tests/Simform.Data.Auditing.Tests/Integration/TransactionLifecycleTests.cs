using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// The transaction the interceptor opens must be released on every exit path, and a failed save
/// must not leave the context believing something the database does not hold.
/// </summary>
public sealed class TransactionLifecycleTests
{
    [Fact]
    public async Task A_concurrency_failure_releases_the_transaction_so_the_next_save_commits()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "original" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync();
            await db.Database.ExecuteSqlRawAsync("DELETE FROM Gadgets");

            gadget.Label = "edited";
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());

            db.Database.CurrentTransaction.ShouldBeNull("the failed save's transaction must not leak");

            db.ChangeTracker.Clear();
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "after" });
            await db.SaveChangesAsync();
        });

        // Read from a fresh scope: only committed data is visible there.
        (await host.InScopeAsync(db => db.Gadgets.Select(g => g.Label).ToListAsync())).ShouldBe(["after"]);
    }

    [Fact]
    public async Task A_synchronous_concurrency_failure_releases_the_transaction()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(db =>
        {
            // Synchronous SaveChanges throughout: the sync interceptor path has its own cleanup.
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "original" });
            db.SaveChanges();

            db.ChangeTracker.Clear();
            var gadget = db.Gadgets.Single();
            db.Database.ExecuteSqlRaw("DELETE FROM Gadgets");
            gadget.Label = "edited";

            Should.Throw<DbUpdateConcurrencyException>(() => db.SaveChanges());
            db.Database.CurrentTransaction.ShouldBeNull();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_cancelled_save_releases_the_transaction_so_the_next_save_commits()
    {
        var cancelFirstInsert = new CancelOnceCommandInterceptor("INSERT INTO \"Gadgets\"");

        await using var host = await AuditingTestHost.CreateAsync(
            configureDbContext: options => options.AddInterceptors(cancelFirstInsert));

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "cancelled" });
            await Should.ThrowAsync<OperationCanceledException>(() => db.SaveChangesAsync());

            db.Database.CurrentTransaction.ShouldBeNull("a cancelled save must not leak its transaction");

            // EF did not accept the change, so it is still pending and can simply be retried.
            await db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Saving_without_accepting_changes_writes_the_business_rows_once()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "unaccepted" });

            // A nested SaveChanges inside the audit write would insert this row a second time and
            // fail on the primary key.
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            db.ChangeTracker.AcceptAllChanges();

            // Nothing left to save, and nothing more to audit.
            (await db.SaveChangesAsync()).ShouldBe(0);
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(1);
        records[0].Action.ShouldBe(AuditAction.Added);
    }

    [Fact]
    public async Task Saving_a_modification_without_accepting_changes_is_audited_once()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "before" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync();
            gadget.Label = "after";
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        });

        (await host.InScopeAsync(db => db.Gadgets.SingleAsync())).Label.ShouldBe("after");
        (await host.GetAuditEntriesAsync()).Count(r => r.Action == AuditAction.Modified).ShouldBe(1);
    }

    [Fact]
    public async Task Fail_closed_leaves_no_tracked_state_that_a_later_save_could_write()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            configureServices: services => services.AddScoped<IAuditSink, TrackThenThrowSink>());

        await host.InScopeAsync(async db =>
        {
            var gadget = new Gadget { Id = Guid.CreateVersion7(), Label = "doomed" };
            db.Gadgets.Add(gadget);

            await Should.ThrowAsync<AuditWriteException>(() => db.SaveChangesAsync());

            // The rolled-back insert must not linger as "Unchanged", and the sink's half-written
            // audit rows must not linger as "Added".
            db.Entry(gadget).State.ShouldBe(EntityState.Detached);
            db.ChangeTracker.Entries<AuditEntry>().ShouldBeEmpty();

            // So a later save on the same context writes nothing on the failed save's behalf.
            (await db.SaveChangesAsync()).ShouldBe(0);
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Fail_open_hands_the_records_to_the_handler_when_the_commit_fails()
    {
        var handler = new RecordingFailureHandler();

        await using var host = await AuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddSingleton<IAuditFailureHandler>(handler);
                services.AddSingleton<IAuditTransactionStrategy, CommitFailsStrategy>();
            });

        await host.InScopeAsync(async db =>
        {
            var gadget = new Gadget { Id = Guid.CreateVersion7(), Label = "uncommitted" };
            db.Gadgets.Add(gadget);

            var ex = await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            ex.Message.ShouldBe("commit failed");

            db.Entry(gadget).State.ShouldBe(EntityState.Detached);
            db.Database.CurrentTransaction.ShouldBeNull();
        });

        handler.Records.Count.ShouldBe(1, "fail-open must never lose the records it promised to keep");
        handler.Failure.ShouldBeOfType<InvalidOperationException>();
        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Simulates cancellation arriving while EF is executing the batch.</summary>
    private sealed class CancelOnceCommandInterceptor(string commandPrefix) : DbCommandInterceptor
    {
        private bool _fired;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired && command.CommandText.Contains(commandPrefix, StringComparison.Ordinal))
            {
                _fired = true;
                throw new OperationCanceledException();
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired && command.CommandText.Contains(commandPrefix, StringComparison.Ordinal))
            {
                _fired = true;
                throw new OperationCanceledException();
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A custom sink that tracks its rows through the context and then fails.</summary>
    private sealed class TrackThenThrowSink : IAuditSink
    {
        public ValueTask WriteAsync(IReadOnlyList<AuditEntry> records, AuditWriteContext context, CancellationToken cancellationToken)
        {
            Write(records, context);
            return ValueTask.CompletedTask;
        }

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
        {
            context.DbContext.Set<AuditEntry>().AddRange(records);
            throw new InvalidOperationException("audit store unavailable");
        }
    }

    /// <summary>Opens a real transaction whose commit fails, as a dropped connection would.</summary>
    private sealed class CommitFailsStrategy : IAuditTransactionStrategy
    {
        public async ValueTask<AuditTransactionLease> EnsureTransactionAsync(DbContext context, CancellationToken cancellationToken) =>
            new(new CommitFailsTransaction(await context.Database.BeginTransactionAsync(cancellationToken)));

        public AuditTransactionLease EnsureTransaction(DbContext context) =>
            new(new CommitFailsTransaction(context.Database.BeginTransaction()));
    }

    private sealed class CommitFailsTransaction(IDbContextTransaction inner) : IDbContextTransaction
    {
        public Guid TransactionId => inner.TransactionId;

        public void Commit() => throw new InvalidOperationException("commit failed");

        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("commit failed");

        public void Rollback() => inner.Rollback();

        public Task RollbackAsync(CancellationToken cancellationToken = default) => inner.RollbackAsync(cancellationToken);

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RecordingFailureHandler : IAuditFailureHandler
    {
        public List<AuditEntry> Records { get; } = [];

        public Exception? Failure { get; private set; }

        public ValueTask OnAuditFailedAsync(IReadOnlyList<AuditEntry> records, Exception failure, CancellationToken cancellationToken)
        {
            Records.AddRange(records);
            Failure = failure;
            return ValueTask.CompletedTask;
        }
    }
}
