using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Interception;

/// <summary>
/// The old/new value semantics for each entity state — the core contract of the package.
/// </summary>
public sealed class ChangeStateTests
{
    [Fact]
    public async Task Added_entity_has_null_old_values_and_populated_new_values()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "first" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");

        record.Action.ShouldBe(AuditAction.Added);
        record.OldValues.ShouldBeNull();
        record.NewValues.ShouldNotBeNull();
        SnapshotJson.StringOrNull(record.NewValues, "Label").ShouldBe("first");
    }

    [Fact]
    public async Task Added_entity_records_a_store_generated_key()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        var id = await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "w", Price = 1m };
            db.Widgets.Add(widget);
            await db.SaveChangesAsync();
            return widget.Id;
        });

        id.ShouldBeGreaterThan(0);

        var record = await host.GetSingleRecordAsync("Widget");

        // This is what the two-phase capture buys: in a single-phase design this would be "0".
        record.EntityId.ShouldBe(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Modified_entity_captures_state_before_and_after()
    {
        await using var host = await AuditingTestHost.CreateAsync();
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

        var records = await host.GetAuditEntriesAsync();
        var modified = records.Single(r => r.Action == AuditAction.Modified);

        SnapshotJson.StringOrNull(modified.OldValues, "Label").ShouldBe("before");
        SnapshotJson.StringOrNull(modified.NewValues, "Label").ShouldBe("after");
        modified.ChangedColumns.ShouldBe("""["Label"]""");
    }

    [Fact]
    public async Task Deleted_entity_has_populated_old_values_and_null_new_values()
    {
        await using var host = await AuditingTestHost.CreateAsync();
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

        var records = await host.GetAuditEntriesAsync();
        var deleted = records.Single(r => r.Action == AuditAction.Deleted);

        deleted.NewValues.ShouldBeNull();
        SnapshotJson.StringOrNull(deleted.OldValues, "Label").ShouldBe("doomed");

        // The entry is detached by the time phase two runs, so the key must have been captured first.
        deleted.EntityId.ShouldBe(id.ToString("D", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Modified_entity_with_no_actual_change_produces_no_record()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "same" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            gadget.Label = "same";
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(1);
        records[0].Action.ShouldBe(AuditAction.Added);
    }

    [Fact]
    public async Task Modified_captures_only_changed_properties_by_default()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        var id = await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "original", Price = 10m };
            db.Widgets.Add(widget);
            await db.SaveChangesAsync();
            return widget.Id;
        });

        await host.InScopeAsync(async db =>
        {
            var widget = await db.Widgets.SingleAsync(w => w.Id == id);
            widget.Price = 20m;
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        var modified = records.Single(r => r.Action == AuditAction.Modified);

        SnapshotJson.Has(modified.NewValues, "Price").ShouldBeTrue();
        SnapshotJson.Has(modified.NewValues, "Id").ShouldBeTrue("the key is always captured");
        SnapshotJson.Has(modified.NewValues, "Name").ShouldBeFalse("Name did not change");
    }

    [Fact]
    public async Task Modified_captures_all_properties_when_configured()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.ModifiedValues = ModifiedValueCapture.AllProperties);

        var id = await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "original", Price = 10m };
            db.Widgets.Add(widget);
            await db.SaveChangesAsync();
            return widget.Id;
        });

        await host.InScopeAsync(async db =>
        {
            var widget = await db.Widgets.SingleAsync(w => w.Id == id);
            widget.Price = 20m;
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        var modified = records.Single(r => r.Action == AuditAction.Modified);

        SnapshotJson.Has(modified.NewValues, "Name").ShouldBeTrue();
    }

    [Fact]
    public async Task Synchronous_SaveChanges_is_audited_too()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "sync" });

            // The less common overload must be intercepted, or auditing silently disappears for
            // callers that use it.
            db.SaveChanges();
            return Task.CompletedTask;
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(1);
        records[0].Action.ShouldBe(AuditAction.Added);
    }

    [Fact]
    public async Task Every_record_carries_user_correlation_and_timestamp()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");

        record.UserId.ShouldBe("user-1");
        record.UserName.ShouldBe("Test User");
        record.TenantId.ShouldBe("tenant-a");
        record.CorrelationId.ShouldBe("corr-1");
        record.Source.ShouldBe("tests");
        record.SchemaVersion.ShouldBe(AuditEntry.CurrentSchemaVersion);
        record.TimestampUtc.ShouldNotBe(default);
    }

    [Fact]
    public async Task Records_from_one_save_share_a_correlation_id()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "a" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "b" });
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();

        records.Count.ShouldBe(2);
        records.Select(r => r.CorrelationId).Distinct().Count().ShouldBe(1);
        records.Select(r => r.TimestampUtc).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task With_no_authenticated_user_auditing_still_produces_a_record()
    {
        // ICurrentUserProvider.GetCurrentUser() returning null is the documented, correct behaviour
        // for an unauthenticated or system context (docs/IDENTITY.md §6) — it must not stop the
        // interceptor from auditing the change, and must not throw. The absence of a user is data
        // (UserId = null), not a reason to skip the record.
        await using var host = await AuditingTestHost.CreateAsync(
            configureServices: services => services.AddSingleton<ICurrentUserProvider>(new NullCurrentUserProvider()));

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "anonymous-write" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");

        record.Action.ShouldBe(AuditAction.Added);
        record.UserId.ShouldBeNull();
        record.UserName.ShouldBeNull();
        record.TenantId.ShouldBeNull();

        // Everything else about the record is captured exactly as it would be for an authenticated
        // change — only attribution is missing.
        SnapshotJson.StringOrNull(record.NewValues, "Label").ShouldBe("anonymous-write");
        record.CorrelationId.ShouldBe("corr-1");
        record.TimestampUtc.ShouldNotBe(default);
    }
}
