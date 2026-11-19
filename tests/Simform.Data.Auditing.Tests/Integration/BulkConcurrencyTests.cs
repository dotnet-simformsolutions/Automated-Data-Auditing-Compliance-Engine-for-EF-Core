using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// <see cref="AuditedBulkOperations"/> never records a value the row did not hold when it was
/// changed, and its memory use is bounded by the chunk size, not by the size of the operation.
/// </summary>
public sealed class BulkConcurrencyTests
{
    [Fact]
    public async Task A_row_changed_in_an_unfiltered_column_between_read_and_update_aborts_the_update()
    {
        // The other writer changes Label on one row; the bulk update neither filters on Label nor
        // assigns it from a constant. Matching on the key alone would apply the update and record
        // "a -> changed-elsewhere-v2" as this caller's change.
        var interloper = new BeforeCommandInterceptor(
            "UPDATE \"Gadgets\"",
            "UPDATE Gadgets SET Label = 'changed-elsewhere' WHERE Label = 'a'");

        await using var host = await AuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(interloper));
        await SeedGadgetsAsync(host, "a", "b");
        var before = (await host.GetAuditEntriesAsync()).Count;

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<AuditConcurrencyException>(() =>
                bulk.ExecuteUpdateAsync(db.Gadgets, db, s => s.SetProperty(g => g.Label, g => g.Label + "-v2")));
        });

        interloper.Fired.ShouldBeTrue();

        // Rolled back as a unit (the simulated writer shared the transaction here), and no record
        // claims a change that was not this caller's.
        (await host.InScopeAsync(db => db.Gadgets.Select(g => g.Label).OrderBy(l => l).ToListAsync())).ShouldBe(["a", "b"]);
        (await host.GetAuditEntriesAsync()).Count.ShouldBe(before);
    }

    [Fact]
    public async Task A_row_changed_between_read_and_delete_aborts_the_delete()
    {
        var interloper = new BeforeCommandInterceptor(
            "DELETE FROM",
            "UPDATE Gadgets SET Label = 'changed-elsewhere' WHERE Label = 'a'");

        await using var host = await AuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(interloper));
        await SeedGadgetsAsync(host, "a", "b");

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<AuditConcurrencyException>(() => bulk.ExecuteDeleteAsync(db.Gadgets, db));
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(2);
        (await host.GetAuditEntriesAsync()).ShouldNotContain(r => r.Action == AuditAction.Deleted);
    }

    [Fact]
    public async Task With_a_concurrency_token_only_key_and_token_are_compared()
    {
        // The other writer bumps the token, as any well-behaved writer of a versioned row does.
        var interloper = new BeforeCommandInterceptor(
            "UPDATE \"Versioned\"",
            "UPDATE Versioned SET Label = 'changed-elsewhere', Version = Version + 1 WHERE Label = 'a'");

        await using var host = await AuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(interloper));
        await host.InScopeAsync(async db =>
        {
            db.Versioned.Add(new Versioned { Id = Guid.CreateVersion7(), Label = "a", Version = 1 });
            db.Versioned.Add(new Versioned { Id = Guid.CreateVersion7(), Label = "b", Version = 1 });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<AuditConcurrencyException>(() =>
                bulk.ExecuteUpdateAsync(db.Versioned, db, s => s.SetProperty(v => v.Version, v => v.Version + 1)));
        });

        (await host.InScopeAsync(db => db.Versioned.Select(v => v.Version).ToListAsync())).ShouldAllBe(v => v == 1);
    }

    [Fact]
    public async Task Without_interference_values_are_matched_exactly_and_the_update_succeeds()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await host.InScopeAsync(async db =>
        {
            db.Versioned.Add(new Versioned { Id = Guid.CreateVersion7(), Label = "a", Version = 1 });
            await db.SaveChangesAsync();
        });

        var updated = await host.InScopeAsync((db, services) => services.GetRequiredService<AuditedBulkOperations>()
            .ExecuteUpdateAsync(db.Versioned, db, s => s.SetProperty(v => v.Version, v => v.Version + 1)));

        updated.ShouldBe(1);
        var record = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Modified);
        SnapshotJson.Parse(record.NewValues).GetProperty("Label").GetString().ShouldBe("a");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_change_tracker_holds_at_most_one_chunk_however_many_rows_are_affected(bool update)
    {
        const int rows = 2_500;
        const int chunk = 500;
        var peak = new TrackerPeakInterceptor();

        await using var host = await AuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(peak));
        await SeedGadgetsAsync(host, [.. Enumerable.Range(0, rows).Select(i => $"row-{i}")]);

        peak.Reset();
        var affected = await host.InScopeAsync(async (db, services) =>
        {
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            return update
                ? await bulk.ExecuteUpdateAsync(db.Gadgets, db, s => s.SetProperty(g => g.Label, "done"))
                : await bulk.ExecuteDeleteAsync(db.Gadgets, db);
        });

        affected.ShouldBe(rows);

        // At worst one chunk of rows plus that chunk's audit records, never the whole operation.
        peak.Peak.ShouldBeLessThanOrEqualTo(2 * chunk);
        (await host.GetAuditEntriesAsync()).Count(r => r.Action != AuditAction.Added).ShouldBe(rows);
    }

    [Fact]
    public async Task An_operation_over_the_row_limit_is_refused_before_anything_changes()
    {
        await using var host = await AuditingTestHost.CreateAsync(configureAuditing: o => o.BulkOperationMaxRows = 2);
        await SeedGadgetsAsync(host, "a", "b", "c");

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var error = await Should.ThrowAsync<InvalidOperationException>(() => bulk.ExecuteDeleteAsync(db.Gadgets, db));
            error.Message.ShouldContain("BulkOperationMaxRows");
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(3);
        (await host.GetAuditEntriesAsync()).ShouldNotContain(r => r.Action == AuditAction.Deleted);
    }

    [Fact]
    public async Task An_operation_within_the_row_limit_runs()
    {
        await using var host = await AuditingTestHost.CreateAsync(configureAuditing: o => o.BulkOperationMaxRows = 2);
        await SeedGadgetsAsync(host, "a", "b");

        var deleted = await host.InScopeAsync((db, services) =>
            services.GetRequiredService<AuditedBulkOperations>().ExecuteDeleteAsync(db.Gadgets, db));

        deleted.ShouldBe(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_non_positive_row_limit_is_rejected_at_startup(int limit)
    {
        var services = new ServiceCollection();
        services.AddDataAuditing(o => o.BulkOperationMaxRows = limit);
        using var provider = services.BuildServiceProvider();

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AuditOptions>>().Value);
    }

    [Fact]
    public async Task Bulk_records_are_fitted_like_interceptor_records()
    {
        var correlation = new string('c', 200);
        await using var host = await AuditingTestHost.CreateAsync(configureServices: services =>
            services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider(correlation)));

        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Add(new LongKeyed { Code = new string('k', 300), Name = "x" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync((db, services) =>
            services.GetRequiredService<AuditedBulkOperations>().ExecuteDeleteAsync(db.LongKeyed, db));

        var deleted = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Deleted);
        deleted.EntityId.Length.ShouldBeLessThanOrEqualTo(256);
        deleted.CorrelationId!.Length.ShouldBeLessThanOrEqualTo(128);
        var metadata = SnapshotJson.Parse(deleted.MetadataJson);
        metadata.GetProperty("bulkOperation").GetBoolean().ShouldBeTrue();
        metadata.GetProperty("fullCorrelationId").GetString().ShouldBe(correlation);
    }

    private static Task SeedGadgetsAsync(AuditingTestHost host, params string[] labels) =>
        host.InScopeAsync(async db =>
        {
            foreach (var label in labels)
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = label });
            }

            await db.SaveChangesAsync();
        });

    /// <summary>
    /// Runs a statement just before the first matching command, on the same connection and
    /// transaction — standing in for another writer that commits in the gap between the read and
    /// the write.
    /// </summary>
    private sealed class BeforeCommandInterceptor(string trigger, string sql) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.StartsWith(trigger, StringComparison.Ordinal))
            {
                Fired = true;
                await using var other = command.Connection!.CreateCommand();
                other.Transaction = command.Transaction;
                other.CommandText = sql;
                await other.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Records the most entries the change tracker held when any command ran.</summary>
    private sealed class TrackerPeakInterceptor : DbCommandInterceptor
    {
        public int Peak { get; private set; }

        public void Reset() => Peak = 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(eventData.Context);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbContext? context)
        {
            if (context is { ChangeTracker.AutoDetectChangesEnabled: false })
            {
                Peak = Math.Max(Peak, context.ChangeTracker.Entries().Count());
            }
        }
    }
}
