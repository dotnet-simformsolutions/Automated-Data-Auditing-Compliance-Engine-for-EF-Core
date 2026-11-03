using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// The storage model: column contract, UTC guarantee, JSON validity, indexes and immutability.
/// </summary>
public sealed class PersistenceTests
{
    [Fact]
    public async Task Timestamps_are_normalised_to_utc_on_write()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "x" });
            await db.SaveChangesAsync();
        });

        var entry = await host.GetSingleRecordAsync("Gadget");

        entry.TimestampUtc.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_timestamp_written_with_a_local_offset_is_still_stored_as_utc()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var local = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.FromHours(5.5));

        await host.InScopeAsync(async db =>
        {
            // Bypasses the interceptor entirely, which is exactly the case the converter exists for:
            // without it, "UTC" would be a convention any direct writer could break.
            using (AuditSuppressionScope.Enter())
            {
                db.Set<AuditEntry>().Add(new AuditEntry
                {
                    Id = Guid.CreateVersion7(),
                    TimestampUtc = local,
                    EntityType = "Manual",
                    EntityId = "1",
                    Action = AuditAction.Added,
                });

                await db.SaveChangesAsync();
            }
        });

        var stored = await host.InScopeAsync(db =>
            db.Set<AuditEntry>().AsNoTracking().SingleAsync(e => e.EntityType == "Manual"));

        stored.TimestampUtc.Offset.ShouldBe(TimeSpan.Zero);
        stored.TimestampUtc.ShouldBe(local.ToUniversalTime());
    }

    [Fact]
    public async Task Old_and_new_values_are_always_valid_json()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            // Quotes, backslashes and newlines are what break naive string concatenation.
            db.Gadgets.Add(new Gadget { Id = id, Label = "he said \"hi\"\\ and\nmoved on" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            gadget.Label = "unicode: é中文 🚀";
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            db.Gadgets.Remove(gadget);
            await db.SaveChangesAsync();
        });

        foreach (var entry in await host.GetAuditEntriesAsync())
        {
            foreach (var json in new[] { entry.OldValues, entry.NewValues, entry.ChangedColumns })
            {
                if (json is not null)
                {
                    Should.NotThrow(() => JsonDocument.Parse(json).Dispose());
                }
            }
        }
    }

    [Fact]
    public async Task The_column_contract_is_populated_for_every_action()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "a" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            gadget.Label = "b";
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var gadget = await db.Gadgets.SingleAsync(g => g.Id == id);
            db.Gadgets.Remove(gadget);
            await db.SaveChangesAsync();
        });

        var entries = await host.GetAuditEntriesAsync();
        entries.Count.ShouldBe(3);

        foreach (var entry in entries)
        {
            entry.Id.ShouldNotBe(Guid.Empty);
            entry.TimestampUtc.ShouldNotBe(default);
            entry.EntityType.ShouldNotBeNullOrWhiteSpace();
            entry.EntityId.ShouldNotBeNullOrWhiteSpace();
            entry.UserId.ShouldBe("user-1");
            entry.CorrelationId.ShouldBe("corr-1");
            entry.SchemaVersion.ShouldBe(AuditEntry.CurrentSchemaVersion);
        }

        entries.Select(e => e.Action).ShouldBe(
            [AuditAction.Added, AuditAction.Modified, AuditAction.Deleted]);
    }

    [Fact]
    public async Task Ids_are_time_ordered_so_inserts_stay_sequential()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        for (var i = 0; i < 5; i++)
        {
            await host.InScopeAsync(async db =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = $"g{i}" });
                await db.SaveChangesAsync();
            });
        }

        var entries = await host.GetAuditEntriesAsync();

        // Version 7 GUIDs embed a timestamp, so insertion order and key order agree and the
        // clustered index does not fragment the way random GUIDs would.
        entries.Select(e => e.Id).ShouldBe(entries.Select(e => e.Id).Order(), ignoreOrder: false);
    }

    [Fact]
    public async Task Entries_from_one_request_are_retrievable_by_correlation_id()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "a" });
            db.Widgets.Add(new Widget { Name = "w", Price = 1m });
            db.CodedItems.Add(new CodedItem { Code = "C", Description = "d" });
            await db.SaveChangesAsync();
        });

        var grouped = await host.InScopeAsync(db => db.Set<AuditEntry>()
            .AsNoTracking()
            .Where(e => e.CorrelationId == "corr-1")
            .ToListAsync());

        // The grouping the correlation id exists for: everything one logical request changed.
        grouped.Count.ShouldBe(3);
        grouped.Select(e => e.EntityType).Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public void The_configuration_declares_the_four_required_indexes()
    {
        // Exercised against a bare ModelBuilder rather than a DbContext: this is a property of the
        // configuration itself, and it keeps the assertion clear of EF's per-context model cache.
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditingConfiguration();

        var entityType = modelBuilder.Model.FindEntityType(typeof(AuditEntry))!;
        var indexes = entityType.GetIndexes()
            .Select(i => string.Join(",", i.Properties.Select(p => p.Name)))
            .ToList();

        indexes.ShouldContain("EntityType,EntityId,TimestampUtc");
        indexes.ShouldContain("UserId,TimestampUtc");
        indexes.ShouldContain("CorrelationId");
        indexes.ShouldContain("TimestampUtc");

        entityType.FindPrimaryKey()!.Properties.Single().Name.ShouldBe("Id");
    }

    [Fact]
    public void Required_columns_are_non_nullable_and_bounded()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditingConfiguration();

        var entityType = modelBuilder.Model.FindEntityType(typeof(AuditEntry))!;

        foreach (var name in new[] { "TimestampUtc", "EntityType", "EntityId", "Action", "SchemaVersion" })
        {
            entityType.FindProperty(name)!.IsNullable.ShouldBeFalse($"{name} must always be present");
        }

        entityType.FindProperty("EntityId")!.GetMaxLength().ShouldBe(256);
        entityType.FindProperty("UserId")!.GetMaxLength().ShouldBe(128);
        entityType.FindProperty("CorrelationId")!.GetMaxLength().ShouldBe(128);

        // Snapshots are unbounded: a wide entity has no sensible fixed length, and
        // AuditOptions.MaxValueLength already caps each individual value.
        entityType.FindProperty("OldValues")!.GetMaxLength().ShouldBeNull();
        entityType.FindProperty("NewValues")!.GetMaxLength().ShouldBeNull();
    }

    [Fact]
    public void Index_creation_can_be_turned_off()
    {
        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyAuditingConfiguration(new AuditStorageOptions { CreateIndexes = false });

        modelBuilder.Model.FindEntityType(typeof(AuditEntry))!.GetIndexes().ShouldBeEmpty();
    }
}
