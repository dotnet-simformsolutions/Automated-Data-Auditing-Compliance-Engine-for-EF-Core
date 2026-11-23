using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// Where SQL Server enforces column lengths and runs real concurrent sessions: legal values never
/// block a write, and a bulk operation never records another session's change.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class SqlServerHardeningTests
{
    [SqlServerFact]
    public async Task A_string_key_wider_than_EntityId_commits_with_its_audit_record()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        var code = Unique(300);

        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Add(new LongKeyed { Code = code, Name = "x" });
            await db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.LongKeyed.CountAsync(e => e.Code == code))).ShouldBe(1);
        var history = await host.InScopeAsync(db => db.Set<AuditEntry>().ForEntity<LongKeyed>(db, code).ToListAsync());
        history.Count.ShouldBe(1);
        history[0].EntityId.Length.ShouldBeLessThanOrEqualTo(256);
    }

    [SqlServerFact]
    public async Task Audit_ids_sort_in_creation_order_so_inserts_append_to_the_clustered_key()
    {
        // SQL Server compares a uniqueidentifier by bytes 10-15 first. A version 7 GUID is random
        // there: ORDER BY Id matched insertion order for 0 of 3,000 rows and the clustered primary
        // key was 99% fragmented. The SQL Server scheme puts the sequence where SQL Server looks.
        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        var labels = Enumerable.Range(0, 200).Select(i => $"seq-{i:D3}").ToList();

        foreach (var label in labels)
        {
            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = label });
                await db.SaveChangesAsync();
            });
        }

        var byId = await host.InScopeAsync(db => db.Set<AuditEntry>()
            .Where(a => a.CorrelationId == host.CorrelationId)
            .OrderBy(a => a.Id)
            .Select(a => a.NewValues)
            .ToListAsync());

        byId.Select(values => SnapshotJson.StringOrNull(values, "Label")).ShouldBe(labels);
    }

    [SqlServerFact]
    public async Task A_composite_key_wider_than_EntityId_commits_with_its_audit_record()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        var itemCode = Unique(200);

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.Add(new TenantItem { TenantId = 900_001, ItemCode = itemCode, Quantity = 1 });
            await db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Set<AuditEntry>().ForEntity<TenantItem>(db, 900_001, itemCode).CountAsync())).ShouldBe(1);
    }

    [SqlServerFact]
    public async Task Over_long_identity_and_correlation_values_do_not_block_the_write()
    {
        var correlation = Unique(200);
        await using var host = await SqlServerAuditingTestHost.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(
                new AuditUser(new string('u', 200), new string('n', 300), new string('t', 200))));
            services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider(correlation));
        });
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "long-identity" });
            await db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Gadgets.CountAsync(g => g.Id == id))).ShouldBe(1);
        var record = await host.InScopeAsync(db => db.Set<AuditEntry>().ForEntity<Gadget>(db, id).SingleAsync());
        record.MetadataJson!.ShouldContain(correlation);
    }

    [SqlServerFact]
    public async Task A_bulk_update_aborts_when_another_session_changes_a_row_in_between()
    {
        var prefix = $"bulk-{Guid.NewGuid():N}-";
        var interloper = new OtherSessionWriter(SqlServerAvailability.ConnectionString, prefix + "a");

        await using var host = await SqlServerAuditingTestHost.CreateAsync(configureDbContext: o => o.AddInterceptors(interloper));
        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = prefix + "a" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = prefix + "b" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            await Should.ThrowAsync<AuditConcurrencyException>(() => bulk.ExecuteUpdateAsync(
                db.Gadgets.Where(g => g.Label.StartsWith(prefix)),
                db,
                s => s.SetProperty(g => g.Label, g => g.Label + "-v2")));
        });

        interloper.Fired.ShouldBeTrue();

        // The other session's committed change stands; this caller's update was rolled back and no
        // record attributes the other session's change to it.
        var labels = await host.InScopeAsync(db => db.Gadgets.Where(g => g.Label.StartsWith(prefix)).Select(g => g.Label).OrderBy(l => l).ToListAsync());
        labels.ShouldBe([prefix + "b", prefix + "changed-by-other-session"]);
        (await host.GetEntriesAsync()).ShouldNotContain(r => r.Action == AuditAction.Modified);
    }

    [SqlServerFact]
    public async Task An_audited_bulk_update_that_swaps_keys_is_refused_and_changes_nothing()
    {
        // SQL Server checks the primary key at the end of the statement, so a swap succeeds there (it
        // fails row by row on SQLite). Every old key still exists afterwards, which is why the
        // setters must be inspected before the update rather than inferred from it.
        var prefix = $"swap-{Guid.NewGuid():N}-";
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();

        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = first, Label = prefix + "first" });
            db.Gadgets.Add(new Gadget { Id = second, Label = prefix + "second" });
            await db.SaveChangesAsync();
        });
        var before = (await host.GetEntriesAsync()).Count;

        await host.InScopeAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var error = await Should.ThrowAsync<InvalidOperationException>(() => bulk.ExecuteUpdateAsync(
                db.Gadgets.Where(g => g.Label.StartsWith(prefix)),
                db,
                s => s.SetProperty(g => g.Id, g => g.Id == first ? second : first)));
            error.Message.ShouldContain("sets the key property");
        });

        (await host.InScopeAsync(db => db.Gadgets.SingleAsync(g => g.Id == first))).Label.ShouldBe(prefix + "first");
        (await host.InScopeAsync(db => db.Gadgets.SingleAsync(g => g.Id == second))).Label.ShouldBe(prefix + "second");
        (await host.GetEntriesAsync()).Count.ShouldBe(before);
    }

    private static string Unique(int length)
    {
        var seed = Guid.NewGuid().ToString("N");
        return (seed + new string('k', length))[..length];
    }

    /// <summary>
    /// Commits a change from a separate connection — a genuinely different session — just before
    /// the bulk wrapper's UPDATE runs.
    /// </summary>
    private sealed class OtherSessionWriter(string connectionString, string label)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("UPDATE [g]", StringComparison.Ordinal))
            {
                Fired = true;
                await using var other = new SqlConnection(connectionString);
                await other.OpenAsync(cancellationToken);
                await using var update = other.CreateCommand();
                update.CommandText = "UPDATE Gadgets SET Label = @changed WHERE Label = @label";
                update.Parameters.AddWithValue("@changed", label[..label.LastIndexOf('-')] + "-changed-by-other-session");
                update.Parameters.AddWithValue("@label", label);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }
}
