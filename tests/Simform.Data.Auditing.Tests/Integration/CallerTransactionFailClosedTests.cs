using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// Fail-closed inside a transaction the caller owns (AUD-002). The business rows are already in that
/// transaction when the audit write fails, so only rolling it back stops a caller that catches the
/// exception and commits from keeping changes with no audit records.
/// </summary>
public sealed class CallerTransactionFailClosedTests
{
    private static readonly string[] ImportLabels = ["import-1", "import-2"];

    [Fact]
    public async Task Catching_and_committing_keeps_no_unaudited_rows()
    {
        var sink = new SwitchableSink { Failing = true };
        await using var host = await CreateHostAsync(sink);

        await host.InScopeAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            // A typical "skip the bad record and carry on" import loop.
            foreach (var label in ImportLabels)
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = label });
                var ex = await Should.ThrowAsync<AuditWriteException>(() => db.SaveChangesAsync());
                ex.Message.ShouldContain("rolled back");
            }

            // The transaction is gone: committing it cannot keep anything.
            await Should.ThrowAsync<InvalidOperationException>(() => transaction.CommitAsync());
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Earlier_work_in_the_callers_transaction_is_rolled_back_too()
    {
        var sink = new SwitchableSink();
        await using var host = await CreateHostAsync(sink);

        await host.InScopeAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "audited" });
            await db.SaveChangesAsync();

            sink.Failing = true;
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "not-audited" });
            await Should.ThrowAsync<AuditWriteException>(() => db.SaveChangesAsync());

            db.Database.CurrentTransaction.ShouldBeNull();
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_synchronous_save_rolls_the_callers_transaction_back()
    {
        var sink = new SwitchableSink { Failing = true };
        await using var host = await CreateHostAsync(sink);

        await host.InScopeAsync(db =>
        {
            using var transaction = db.Database.BeginTransaction();

            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "sync" });
            Should.Throw<AuditWriteException>(() => db.SaveChanges());
            Should.Throw<InvalidOperationException>(() => transaction.Commit());
            return Task.CompletedTask;
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
    }

    [Fact]
    public async Task The_rollback_can_be_turned_off_and_the_exception_then_says_so()
    {
        var sink = new SwitchableSink { Failing = true };
        await using var host = await CreateHostAsync(sink, o => o.RollBackCallerTransactionOnFailure = false);

        await host.InScopeAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "kept-open" });
            var ex = await Should.ThrowAsync<AuditWriteException>(() => db.SaveChangesAsync());

            ex.Message.ShouldContain("NOT rolled back");
            db.Database.CurrentTransaction.ShouldNotBeNull();
            await transaction.RollbackAsync();
        });
    }

    [Fact]
    public async Task An_audited_bulk_operation_rolls_the_callers_transaction_back_when_the_audit_write_fails()
    {
        var sink = new SwitchableSink();
        await using var host = await CreateHostAsync(sink);
        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "stale" });
            await db.SaveChangesAsync();
        });

        sink.Failing = true;
        await host.InScopeAsync(async (db, services) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();

            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<InvalidOperationException>(
                () => bulk.ExecuteDeleteAsync(db.Gadgets.Where(g => g.Label == "stale"), db));

            await Should.ThrowAsync<InvalidOperationException>(() => transaction.CommitAsync());
        });

        // The delete was not kept, because its audit record could not be written.
        (await host.InScopeAsync(db => db.Gadgets.CountAsync(g => g.Label == "stale"))).ShouldBe(1);
    }

    [Fact]
    public async Task A_transaction_the_package_owns_is_unaffected_by_the_option()
    {
        var sink = new SwitchableSink { Failing = true };
        await using var host = await CreateHostAsync(sink, o => o.RollBackCallerTransactionOnFailure = false);

        await Should.ThrowAsync<AuditWriteException>(() => host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "owned" });
            await db.SaveChangesAsync();
        }));

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(0);
    }

    private static Task<AuditingTestHost> CreateHostAsync(SwitchableSink sink, Action<AuditOptions>? configure = null) =>
        AuditingTestHost.CreateAsync(
            configureAuditing: o =>
            {
                o.FailureMode = AuditFailureMode.FailClosed;
                configure?.Invoke(o);
            },
            configureServices: services => services.AddSingleton<IAuditSink>(sink));

    /// <summary>The real sink, until <see cref="Failing"/> is set: then the audit store is "down".</summary>
    private sealed class SwitchableSink : IAuditSink
    {
        private readonly DbContextAuditSink _inner = new();

        public bool Failing { get; set; }

        public ValueTask WriteAsync(
            IReadOnlyList<AuditEntry> records,
            AuditWriteContext context,
            CancellationToken cancellationToken) =>
            Failing
                ? throw new InvalidOperationException("audit store unavailable")
                : _inner.WriteAsync(records, context, cancellationToken);

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
        {
            if (Failing)
            {
                throw new InvalidOperationException("audit store unavailable");
            }

            _inner.Write(records, context);
        }
    }
}
