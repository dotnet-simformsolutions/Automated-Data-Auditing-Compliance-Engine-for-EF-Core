using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// The behavioural test suite re-run against a real SQL Server instance rather than mocked EF Core
/// behaviour or the SQLite in-memory provider the rest of the suite deliberately uses.
/// </summary>
/// <remarks>
/// <para>
/// Every other test in this project runs on SQLite in-memory — on purpose: it is the enforcement
/// mechanism behind the package's provider-independence claim (see
/// <c>Fixtures/AuditingTestHost.cs</c>). But SQLite is not the production target, and a handful of
/// claims are worth proving against the real thing: that transactions genuinely roll back the
/// business write under SQL Server's own lock and isolation semantics, that a real
/// <c>datetimeoffset</c> column round-trips the way the SQLite tier's converter assumes, and that
/// nothing here was accidentally relying on SQLite-specific behaviour.
/// </para>
/// <para>
/// Skips cleanly, with a clear reason, when no SQL Server instance is reachable — see
/// <see cref="SqlServerFactAttribute"/> and <see cref="SqlServerAvailability"/>. In this
/// repository's own environment a server is present and every test below runs for real.
/// </para>
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
public sealed class SqlServerIntegrationTests
{
    [SqlServerFact]
    public async Task Create_produces_an_Added_entry_with_the_full_required_shape()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "created-on-sql-server" });
            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleEntryAsync("Gadget");

        entry.Action.ShouldBe(AuditAction.Added);
        entry.OldValues.ShouldBeNull();
        entry.NewValues.ShouldNotBeNull();
        SnapshotJson.StringOrNull(entry.NewValues, "Label").ShouldBe("created-on-sql-server");
        entry.UserId.ShouldBe("user-1");
        entry.TimestampUtc.ShouldNotBe(default);
        entry.CorrelationId.ShouldBe(host.CorrelationId);
    }

    [SqlServerFact]
    public async Task Update_produces_a_Modified_entry_with_old_and_new_values()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "before" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            gadget.Label = "after";
            await db.SaveChangesAsync();
        });

        var entries = await host.GetEntriesAsync();
        var modified = entries.Single(e => e.Action == AuditAction.Modified);

        SnapshotJson.StringOrNull(modified.OldValues, "Label").ShouldBe("before");
        SnapshotJson.StringOrNull(modified.NewValues, "Label").ShouldBe("after");
    }

    [SqlServerFact]
    public async Task Delete_produces_a_Deleted_entry_with_old_values_and_no_new_values()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "doomed" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            db.Gadgets.Remove(gadget);
            await db.SaveChangesAsync();
        });

        var entries = await host.GetEntriesAsync();
        var deleted = entries.Single(e => e.Action == AuditAction.Deleted);

        deleted.NewValues.ShouldBeNull();
        SnapshotJson.StringOrNull(deleted.OldValues, "Label").ShouldBe("doomed");
    }

    [SqlServerFact]
    public async Task One_SaveChanges_across_multiple_entities_gives_each_its_own_record_sharing_one_correlation_id()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "a" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "b" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "c" });
            await db.SaveChangesAsync();
        });

        var entries = await host.GetEntriesAsync();

        entries.Count.ShouldBe(3);
        entries.Select(e => e.Id).Distinct().Count().ShouldBe(3, "each entity gets its own record");
        entries.ShouldAllBe(e => e.CorrelationId == host.CorrelationId);
    }

    [SqlServerFact]
    public async Task Current_user_information_is_captured()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleEntryAsync("Gadget");

        entry.UserId.ShouldBe("user-1");
        entry.UserName.ShouldBe("Test User");
        entry.TenantId.ShouldBe("tenant-a");
    }

    [SqlServerFact]
    public async Task AuditIgnore_attribute_keeps_the_property_out_of_the_JSON_on_real_SQL_Server()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account
            {
                Id = Guid.CreateVersion7(),
                UserName = "jo",
                InternalRating = "should-never-appear",
            });

            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleEntryAsync("Account");

        SnapshotJson.Has(entry.NewValues, "InternalRating").ShouldBeFalse();
        entry.NewValues!.ShouldNotContain("should-never-appear");
    }

    [SqlServerFact]
    public async Task Configured_ignored_entities_produce_no_audit_entries()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync(
            options => options.IgnoredEntities = ["CodedItem"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = $"IGN-{Guid.CreateVersion7():N}", Description = "d" });
            await db.SaveChangesAsync();
        });

        (await host.GetEntriesAsync()).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task Composite_primary_keys_are_captured_correctly()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        // A tenant id unique to this host avoids colliding with any other test's rows on the shared
        // database — the composite key formatter's output has to remain deterministic regardless.
        var tenantId = (int)(DateTime.UtcNow.Ticks % 1_000_000);

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.Add(new TenantItem { TenantId = tenantId, ItemCode = "SKU-1", Quantity = 3 });
            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleEntryAsync("TenantItem");

        entry.EntityId.ShouldBe($"TenantId={tenantId}|ItemCode=SKU-1");
        var key = SnapshotJson.Parse(entry.EntityKeyJson);
        key.GetProperty("TenantId").GetInt32().ShouldBe(tenantId);
        key.GetProperty("ItemCode").GetString().ShouldBe("SKU-1");
    }

    [SqlServerFact]
    public async Task With_no_authenticated_user_auditing_still_works()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync(
            configureServices: services => services.AddSingleton<ICurrentUserProvider>(new NullCurrentUserProvider()));

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "anonymous" });
            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleEntryAsync("Gadget");

        entry.Action.ShouldBe(AuditAction.Added);
        entry.UserId.ShouldBeNull();
    }

    [SqlServerFact]
    public async Task AuditEntry_does_not_audit_itself()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var entries = await host.GetEntriesAsync();

        entries.Count.ShouldBe(1);
        entries.ShouldAllBe(e => !e.EntityType.EndsWith("AuditEntry", StringComparison.Ordinal));
    }

    [SqlServerFact]
    public async Task An_already_cancelled_token_stops_the_save_on_real_SQL_Server_without_writing_an_entry()
    {
        await using var host = await SqlServerAuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "should-not-persist" });

            await Should.ThrowAsync<OperationCanceledException>(
                () => db.SaveChangesAsync(new CancellationToken(canceled: true)));
        });

        (await host.GetEntriesAsync()).ShouldBeEmpty();
    }

    [SqlServerFact]
    public async Task Fail_closed_rolls_the_business_write_back_on_real_SQL_Server()
    {
        // The strongest proof of "audit records participate correctly in the chosen transaction
        // design": under SQL Server's own transaction semantics, not SQLite's, an audit write
        // failure still takes the business write down with it.
        await using var host = await SqlServerAuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailClosed,
            configureServices: services => services.AddScoped<IAuditSink, ThrowingSink>());

        var id = Guid.CreateVersion7();

        await Should.ThrowAsync<AuditWriteException>(async () =>
            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = id, Label = "doomed-on-sql-server" });
                await db.SaveChangesAsync();
            }));

        var survived = await host.InScopeAsync(db => db.Gadgets.AnyAsync(g => g.Id == id));
        survived.ShouldBeFalse();
    }

    [SqlServerFact]
    public async Task Fail_open_keeps_the_business_write_on_real_SQL_Server()
    {
        var handler = new RecordingFailureHandler();
        var id = Guid.CreateVersion7();

        await using var host = await SqlServerAuditingTestHost.CreateAsync(
            configureAuditing: options => options.FailureMode = AuditFailureMode.FailOpen,
            configureServices: services =>
            {
                services.AddScoped<IAuditSink, ThrowingSink>();
                services.AddSingleton<IAuditFailureHandler>(handler);
            });

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "survives-on-sql-server" });
            await db.SaveChangesAsync();
        });

        var survived = await host.InScopeAsync(db => db.Gadgets.AnyAsync(g => g.Id == id));
        survived.ShouldBeTrue();
        handler.Records.ShouldNotBeEmpty();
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
}
