using System.Text.Json;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Serialization;

/// <summary>
/// The configuration-driven surface: key types, ignored entities and properties, and JSON options.
/// </summary>
public sealed class ConfigurationTests
{
    [Fact]
    public async Task String_primary_keys_are_supported()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "SKU-ABC", Description = "a coded item" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        record.EntityId.ShouldBe("SKU-ABC");
        record.EntityKeyJson.ShouldBeNull();
    }

    [Fact]
    public async Task Integer_and_guid_keys_render_without_culture_formatting()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var guid = Guid.CreateVersion7();

        var intId = await host.InScopeAsync(async db =>
        {
            var widget = new Widget { Name = "w", Price = 1000000.5m };
            db.Widgets.Add(widget);
            db.Gadgets.Add(new Gadget { Id = guid, Label = "g" });
            await db.SaveChangesAsync();
            return widget.Id;
        });

        var records = await host.GetAuditEntriesAsync();

        records.Single(r => r.EntityType.EndsWith("Widget", StringComparison.Ordinal))
            .EntityId.ShouldBe(intId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // No thousands separators, no localised decimal comma: the value must round-trip.
        records.Single(r => r.EntityType.EndsWith("Gadget", StringComparison.Ordinal))
            .EntityId.ShouldBe(guid.ToString("D", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Entities_ignored_by_configuration_produce_no_records()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredEntities = ["CodedItem"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "kept" });
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();

        records.Count.ShouldBe(1);
        records[0].EntityType.ShouldEndWith("Gadget", Case.Sensitive);
    }

    [Fact]
    public async Task Properties_ignored_by_bare_name_are_dropped_from_every_entity()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredProperties = ["Description"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "should-not-appear" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        SnapshotJson.Has(record.NewValues, "Description").ShouldBeFalse();
        record.NewValues!.ShouldNotContain("should-not-appear");
    }

    [Fact]
    public async Task Properties_ignored_by_qualified_name_affect_only_that_entity()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredProperties = ["CodedItem.Confidential"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d", Confidential = "secret" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "kept" });
            await db.SaveChangesAsync();
        });

        var coded = await host.GetSingleRecordAsync("CodedItem");
        var gadget = await host.GetSingleRecordAsync("Gadget");

        SnapshotJson.Has(coded.NewValues, "Confidential").ShouldBeFalse();
        SnapshotJson.Has(coded.NewValues, "Description").ShouldBeTrue();
        SnapshotJson.Has(gadget.NewValues, "Label").ShouldBeTrue();
    }

    [Fact]
    public async Task A_key_is_never_dropped_even_when_configured_as_ignored()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredProperties = ["Code"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        // Without the key the record cannot be tied to a row, so an ignored key is masked, not
        // omitted — the record stays usable while the value stays out of the log.
        record.EntityId.ShouldBe("X");
        SnapshotJson.StringOrNull(record.NewValues, "Code").ShouldBe("***");
    }

    [Fact]
    public async Task Json_naming_policy_is_applied_to_snapshots()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.Json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        SnapshotJson.Has(record.NewValues, "description").ShouldBeTrue();
        SnapshotJson.Has(record.NewValues, "Description").ShouldBeFalse();
    }

    [Fact]
    public async Task Key_json_ignores_the_naming_policy_so_it_stays_joinable()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.Json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.Add(new TenantItem { TenantId = 7, ItemCode = "SKU-1", Quantity = 1 });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("TenantItem");

        // The key is an identifier that is indexed and joined against, so it must render the same
        // way regardless of how snapshots are styled.
        record.EntityId.ShouldBe("TenantId=7|ItemCode=SKU-1");
        SnapshotJson.Parse(record.EntityKeyJson).GetProperty("TenantId").GetInt32().ShouldBe(7);
    }

    [Fact]
    public async Task Json_indentation_is_configurable()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.Json.WriteIndented = true);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        record.NewValues!.ShouldContain("\n");
    }

    [Fact]
    public async Task Snapshots_are_compact_by_default()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "X", Description = "d" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        record.NewValues!.ShouldNotContain("\n");
    }

    [Fact]
    public async Task Navigation_properties_are_never_serialized()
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

        var record = await host.GetSingleRecordAsync("Widget");
        var root = SnapshotJson.Parse(record.NewValues);

        // Only scalars and the owned type. A navigation would cycle, trigger lazy loads from inside
        // an interceptor, and duplicate state the related entity's own record already holds.
        foreach (var property in root.EnumerateObject())
        {
            var isScalarOrOwned = property.Value.ValueKind != JsonValueKind.Array;
            isScalarOrOwned.ShouldBeTrue($"{property.Name} should not be a collection navigation");
        }

        root.TryGetProperty("Location", out _).ShouldBeTrue("owned types are the one exception");
    }
}
