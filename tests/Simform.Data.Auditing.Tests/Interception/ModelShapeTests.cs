using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Interception;

/// <summary>
/// Composite keys, shadow properties, owned types and excluded types — the model shapes that a naive
/// implementation gets wrong.
/// </summary>
public sealed class ModelShapeTests
{
    [Fact]
    public async Task Composite_key_is_rendered_canonically_and_as_json()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.Add(new TenantItem { TenantId = 7, ItemCode = "SKU-1", Quantity = 3 });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("TenantItem");

        record.EntityId.ShouldBe("TenantId=7|ItemCode=SKU-1");

        var key = SnapshotJson.Parse(record.EntityKeyJson);
        key.GetProperty("TenantId").GetInt32().ShouldBe(7);
        key.GetProperty("ItemCode").GetString().ShouldBe("SKU-1");
    }

    [Fact]
    public async Task Single_key_is_rendered_bare_with_no_key_json()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "x" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");

        record.EntityId.ShouldBe(id.ToString("D", System.Globalization.CultureInfo.InvariantCulture));
        record.EntityKeyJson.ShouldBeNull("a single key needs no JSON form");
    }

    [Fact]
    public async Task Shadow_properties_are_captured()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "w", Price = 1m };
            db.Widgets.Add(widget);
            db.Entry(widget).Property<string>("Region").CurrentValue = "EMEA";
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Widget");

        // Shadow properties routinely hold the foreign keys and timestamps that explain a change.
        SnapshotJson.StringOrNull(record.NewValues, "Region").ShouldBe("EMEA");
    }

    [Fact]
    public async Task Shadow_properties_can_be_excluded()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IncludeShadowProperties = false);

        await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "w", Price = 1m };
            db.Widgets.Add(widget);
            db.Entry(widget).Property<string>("Region").CurrentValue = "EMEA";
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Widget");

        SnapshotJson.Has(record.NewValues, "Region").ShouldBeFalse();
        SnapshotJson.Has(record.NewValues, "Id").ShouldBeTrue("the key is captured regardless");
    }

    [Fact]
    public async Task Owned_entity_is_nested_in_the_owner_snapshot()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Widgets.Add(new Widget
            {
                Name = "w",
                Price = 1m,
                Location = new Location { City = "Ahmedabad", Country = "IN" },
            });

            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();

        // One record for the widget, not a second phantom one for the owned Location.
        records.Count.ShouldBe(1);

        var location = SnapshotJson.Parse(records[0].NewValues).GetProperty("Location");
        location.GetProperty("City").GetString().ShouldBe("Ahmedabad");
        location.GetProperty("Country").GetString().ShouldBe("IN");
    }

    [Fact]
    public async Task Owned_entity_change_audits_the_owner_even_when_the_owner_is_unchanged()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        var id = await host.InScopeAsync(async db =>
        {
            var widget = new Widget
            {
                Name = "w",
                Price = 1m,
                Location = new Location { City = "Ahmedabad", Country = "IN" },
            };

            db.Widgets.Add(widget);
            await db.SaveChangesAsync();
            return widget.Id;
        });

        await host.InScopeAsync(async db =>
        {
            var widget = await db.Widgets.SingleAsync(w => w.Id == id);

            // Only the owned part moves. The widget row itself stays Unchanged.
            widget.Location.City = "Surat";
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        var modified = records.Single(r => r.Action == AuditAction.Modified);

        modified.EntityType.ShouldEndWith("Widget", Case.Sensitive);
        SnapshotJson.Parse(modified.OldValues).GetProperty("Location").GetProperty("City")
            .GetString().ShouldBe("Ahmedabad");
        SnapshotJson.Parse(modified.NewValues).GetProperty("Location").GetProperty("City")
            .GetString().ShouldBe("Surat");
        modified.ChangedColumns!.ShouldContain("Location.City");

        // The owned entry was loaded, so its original values are real: no reliability warning.
        modified.MetadataJson.ShouldBeNull();
    }

    [Fact]
    public async Task Excluded_entity_types_produce_no_records()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Ignored.Add(new Ignored { Id = 1, Value = "noise" });
            await db.SaveChangesAsync();
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Audit_records_do_not_audit_themselves()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();

        records.Count.ShouldBe(1);
        records.ShouldAllBe(r => !r.EntityType.EndsWith("AuditEntry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entity_type_and_clr_type_are_both_recorded()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");

        record.EntityType.ShouldNotBeNullOrEmpty();
        record.ClrTypeName.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Values_longer_than_the_limit_are_truncated()
    {
        await using var host = await AuditingTestHost.CreateAsync(options => options.MaxValueLength = 16);

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = new string('x', 500) });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Gadget");
        var label = SnapshotJson.StringOrNull(record.NewValues, "Label");

        label.ShouldNotBeNull();
        label.ShouldEndWith("[truncated]");
        label.Length.ShouldBeLessThan(100);
    }

    [Fact]
    public async Task Truncation_never_splits_a_surrogate_pair()
    {
        // The 16-character limit lands between the two halves of the emoji. Keeping the high half
        // alone would store U+FFFD, so the cut steps back one character instead.
        await using var host = await AuditingTestHost.CreateAsync(options => options.MaxValueLength = 16);

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = new string('x', 15) + "\U0001F600tail" });
            await db.SaveChangesAsync();
        });

        var label = SnapshotJson.StringOrNull((await host.GetSingleRecordAsync("Gadget")).NewValues, "Label");

        label.ShouldBe(new string('x', 15) + "\u2026[truncated]");
        label!.ShouldNotContain('\uFFFD');
    }
}
