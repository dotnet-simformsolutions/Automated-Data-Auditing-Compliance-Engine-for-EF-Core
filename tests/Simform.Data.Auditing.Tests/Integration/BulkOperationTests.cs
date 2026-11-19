using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// <see cref="AuditedBulkOperations"/>: every affected row audited, no unaudited row affected, and
/// old values taken from the database rather than from in-memory edits.
/// </summary>
public sealed class BulkOperationTests
{
    [Fact]
    public async Task Audited_bulk_update_records_old_and_new_values_for_every_row()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await SeedAsync(host, "stale-1", "stale-2", "keep");

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var updated = await bulk.ExecuteUpdateAsync(
                db.Gadgets.Where(g => g.Label.StartsWith("stale")),
                db,
                s => s.SetProperty(g => g.Label, "archived"));

            updated.ShouldBe(2);
        });

        var updates = (await host.GetAuditEntriesAsync()).Where(r => r.Action == AuditAction.Modified).ToList();
        updates.Count.ShouldBe(2);
        updates.Select(r => SnapshotJson.StringOrNull(r.OldValues, "Label")).Order().ShouldBe(["stale-1", "stale-2"]);
        updates.ShouldAllBe(r => SnapshotJson.StringOrNull(r.NewValues, "Label") == "archived");
    }

    [Fact]
    public async Task Unrelated_pending_edits_are_neither_saved_nor_lost_by_a_bulk_operation()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await SeedAsync(host, "stale");

        await host.InScopeAsync(async (db, services) =>
        {
            var pending = new Gadget { Id = Guid.CreateVersion7(), Label = "pending" };
            db.Gadgets.Add(pending);

            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await bulk.ExecuteDeleteAsync(db.Gadgets.Where(g => g.Label == "stale"), db);

            // The audit write saved its own rows only.
            db.Entry(pending).State.ShouldBe(EntityState.Added);
            (await host.InScopeAsync(other => other.Gadgets.CountAsync(g => g.Label == "pending"))).ShouldBe(0);

            // And the pending edit is audited when the application saves it.
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count(r => r.Action == AuditAction.Added && r.NewValues!.Contains("pending")).ShouldBe(1);
    }

    [Fact]
    public async Task A_targeted_row_with_unsaved_edits_is_refused_and_nothing_is_written()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await SeedAsync(host, "stale");

        await host.InScopeAsync(async (db, services) =>
        {
            var tracked = await db.Gadgets.SingleAsync();
            tracked.Label = "stale-but-edited-in-memory";

            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<InvalidOperationException>(() =>
                bulk.ExecuteDeleteAsync(db.Gadgets.Where(g => g.Label.StartsWith("stale")), db));
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(1);
        (await host.GetAuditEntriesAsync()).ShouldNotContain(r => r.Action == AuditAction.Deleted);
    }

    [Fact]
    public async Task Old_values_come_from_the_database_not_from_a_stale_tracked_instance()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await SeedAsync(host, "as-loaded");

        await host.InScopeAsync(async (db, services) =>
        {
            // Loaded and tracked, then changed in the database behind the context's back.
            _ = await db.Gadgets.SingleAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE Gadgets SET Label = 'in-database'");

            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await bulk.ExecuteDeleteAsync(db.Gadgets, db);
        });

        var deleted = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Deleted);
        SnapshotJson.StringOrNull(deleted.OldValues, "Label").ShouldBe("in-database");
    }

    [Fact]
    public async Task A_row_inserted_between_the_read_and_the_delete_is_not_deleted_unaudited()
    {
        var concurrentInsert = new BeforeCommandInterceptor(
            "DELETE FROM",
            $"INSERT INTO Gadgets (Id, Label) VALUES ('{Guid.CreateVersion7().ToString().ToUpperInvariant()}', 'stale-late')");

        await using var host = await AuditingTestHost.CreateAsync(
            configureDbContext: options => options.AddInterceptors(concurrentInsert));
        await SeedAsync(host, "stale-1", "stale-2");

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var deleted = await bulk.ExecuteDeleteAsync(db.Gadgets.Where(g => g.Label.StartsWith("stale")), db);
            deleted.ShouldBe(2);
        });

        concurrentInsert.Fired.ShouldBeTrue();

        // The late row matched the predicate but was never read, so it was never audited — and so
        // it must not have been deleted either.
        (await host.InScopeAsync(db => db.Gadgets.Select(g => g.Label).ToListAsync())).ShouldBe(["stale-late"]);
        (await host.GetAuditEntriesAsync()).Count(r => r.Action == AuditAction.Deleted).ShouldBe(2);
    }

    [Fact]
    public async Task A_row_removed_between_the_read_and_the_delete_aborts_the_operation()
    {
        var concurrentDelete = new BeforeCommandInterceptor(
            "DELETE FROM",
            "DELETE FROM Gadgets WHERE Label = 'stale-2'");

        await using var host = await AuditingTestHost.CreateAsync(
            configureDbContext: options => options.AddInterceptors(concurrentDelete));
        await SeedAsync(host, "stale-1", "stale-2");

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<AuditConcurrencyException>(() =>
                bulk.ExecuteDeleteAsync(db.Gadgets.Where(g => g.Label.StartsWith("stale")), db));
        });

        // Rolled back as a unit — including the simulated concurrent delete, which ran in the same
        // transaction here — so nothing claims a deletion that did not happen.
        (await host.InScopeAsync(db => db.Gadgets.CountAsync())).ShouldBe(2);
        (await host.GetAuditEntriesAsync()).ShouldNotContain(r => r.Action == AuditAction.Deleted);
    }

    [Fact]
    public async Task Composite_keys_are_restricted_correctly()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.AddRange(
                new TenantItem { TenantId = 1, ItemCode = "A", Quantity = 0 },
                new TenantItem { TenantId = 1, ItemCode = "B", Quantity = 5 },
                new TenantItem { TenantId = 2, ItemCode = "A", Quantity = 0 });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var deleted = await bulk.ExecuteDeleteAsync(db.TenantItems.Where(t => t.Quantity == 0), db);
            deleted.ShouldBe(2);
        });

        (await host.InScopeAsync(db => db.TenantItems.Select(t => t.ItemCode).ToListAsync())).ShouldBe(["B"]);
        (await host.GetAuditEntriesAsync()).Count(r => r.Action == AuditAction.Deleted).ShouldBe(2);
    }

    [Fact]
    public async Task Bulk_update_reads_new_values_in_chunks_not_row_by_row()
    {
        // 600 rows: one SELECT for the keys, then per chunk of up to 500 rows one SELECT (old values),
        // one UPDATE and one SELECT (new values) — a handful of statements, not one per row.
        var counter = new SelectCounter();
        await using var host = await AuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(counter));
        await SeedAsync(host, [.. Enumerable.Range(0, 600).Select(i => $"bulk-{i}")]);

        counter.Selects = 0;
        await host.InScopeAsync(async (db, services) =>
        {
            var updated = await services.GetRequiredService<AuditedBulkOperations>().ExecuteUpdateAsync(
                db.Gadgets.Where(g => g.Label.StartsWith("bulk-")),
                db,
                s => s.SetProperty(g => g.Label, "done"));

            updated.ShouldBe(600);
        });

        counter.Selects.ShouldBeLessThanOrEqualTo(1 + (2 * (int)Math.Ceiling(600 / 500.0)));

        var updates = (await host.GetAuditEntriesAsync()).Where(r => r.Action == AuditAction.Modified).ToList();
        updates.Count.ShouldBe(600);
        updates.ShouldAllBe(r => SnapshotJson.StringOrNull(r.NewValues, "Label") == "done");
        updates.Select(r => r.EntityId).Distinct().Count().ShouldBe(600);
    }

    [Fact]
    public async Task An_instance_the_caller_already_tracks_is_refreshed_by_a_bulk_update()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        await SeedAsync(host, "tracked", "untracked");

        await host.InScopeAsync(async (db, services) =>
        {
            var mine = await db.Gadgets.SingleAsync(g => g.Label == "tracked");

            await services.GetRequiredService<AuditedBulkOperations>().ExecuteUpdateAsync(
                db.Gadgets,
                db,
                s => s.SetProperty(g => g.Label, g => g.Label + "-v2"));

            // The caller's reference is still tracked and shows the database's new value.
            mine.Label.ShouldBe("tracked-v2");
            db.Entry(mine).State.ShouldBe(EntityState.Unchanged);
        });

        var updates = (await host.GetAuditEntriesAsync()).Where(r => r.Action == AuditAction.Modified).ToList();
        updates.Select(r => SnapshotJson.StringOrNull(r.NewValues, "Label")).Order().ShouldBe(["tracked-v2", "untracked-v2"]);
    }

    private static Task SeedAsync(AuditingTestHost host, params string[] labels) =>
        host.InScopeAsync(async db =>
        {
            foreach (var label in labels)
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = label });
            }

            await db.SaveChangesAsync();
        });

    private sealed class SelectCounter : DbCommandInterceptor
    {
        public int Selects { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                Selects++;
            }

            return ValueTask.FromResult(result);
        }
    }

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
}
