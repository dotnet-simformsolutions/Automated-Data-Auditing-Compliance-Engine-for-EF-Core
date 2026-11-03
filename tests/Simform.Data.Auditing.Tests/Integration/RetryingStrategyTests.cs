using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// Contexts with a retrying execution strategy (<c>EnableRetryOnFailure</c>): a plain save is
/// refused with directions, and <c>SaveChangesAuditedAsync</c> runs the save, its audit records and
/// any retries inside the strategy.
/// </summary>
public sealed class RetryingStrategyTests
{
    [Fact]
    public async Task A_plain_save_is_refused_with_a_pointer_to_the_helper()
    {
        await using var host = await CreateHostAsync();

        var ex = await Should.ThrowAsync<AuditingConfigurationException>(async () =>
            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "plain" });
                await db.SaveChangesAsync();
            }));

        ex.Message.ShouldContain("SaveChangesAuditedAsync");
    }

    [Fact]
    public async Task The_helper_saves_and_audits_in_one_transaction()
    {
        await using var host = await CreateHostAsync();

        await host.InScopeAsync(async db =>
        {
            var gadget = new Gadget { Id = Guid.CreateVersion7(), Label = "wrapped" };
            db.Gadgets.Add(gadget);

            (await db.SaveChangesAuditedAsync()).ShouldBe(1);
            db.Entry(gadget).State.ShouldBe(EntityState.Unchanged);
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_synchronous_helper_works_too()
    {
        await using var host = await CreateHostAsync();

        await host.InScopeAsync(db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "sync" });
            db.SaveChangesAudited().ShouldBe(1);
            return Task.CompletedTask;
        });

        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_retried_save_is_audited_exactly_once()
    {
        var failOnce = new FailFirstInsertInterceptor();
        await using var host = await CreateHostAsync(failOnce);

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "retried" });
            await db.SaveChangesAuditedAsync();
        });

        failOnce.Failed.ShouldBeTrue("the first attempt must have failed for this test to mean anything");
        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    private static Task<AuditingTestHost> CreateHostAsync(IInterceptor? extra = null) =>
        AuditingTestHost.CreateAsync(configureDbContext: options =>
        {
            // Updates the SQLite options the host already configured, as EnableRetryOnFailure would.
            new SqliteDbContextOptionsBuilder(options).ExecutionStrategy(d => new TestRetryingStrategy(d));

            if (extra is not null)
            {
                options.AddInterceptors(extra);
            }
        });

    private sealed class TransientTestException() : Exception("simulated transient failure");

    private sealed class TestRetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(5))
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientTestException;
    }

    /// <summary>Throws a transient error on the first business insert only.</summary>
    private sealed class FailFirstInsertInterceptor : DbCommandInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            FailIfFirstInsert(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            FailIfFirstInsert(command);
            return ValueTask.FromResult(result);
        }

        private void FailIfFirstInsert(DbCommand command)
        {
            if (!Failed && command.CommandText.Contains("INSERT INTO \"Gadgets\"", StringComparison.Ordinal))
            {
                Failed = true;
                throw new TransientTestException();
            }
        }
    }
}
