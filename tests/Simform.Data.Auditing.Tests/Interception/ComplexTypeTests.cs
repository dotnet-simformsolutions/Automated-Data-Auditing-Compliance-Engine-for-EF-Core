using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Interception;

/// <summary>
/// EF Core complex types (<c>ComplexProperty</c> / <c>ComplexCollection</c>).
/// </summary>
/// <remarks>
/// A change confined to a complex type marks the entity Modified but touches none of its own
/// scalar properties, so without explicit support it would be recorded as "nothing changed" — and
/// dropped. These tests pin that it is captured, and that masking still applies inside it.
/// </remarks>
public sealed class ComplexTypeTests
{
    private static Customer NewCustomer() => new()
    {
        Id = Guid.CreateVersion7(),
        Name = "Acme",
        Address = new Address
        {
            Street = "1 Main St",
            City = "Springfield",
            DoorCode = "4321",
            Geo = new GeoPoint { Latitude = 1.5, Longitude = 2.5 },
        },
        Phones = [new Phone { Kind = "work", Number = "555-0100" }],
    };

    [Fact]
    public async Task A_change_to_a_complex_property_member_is_audited()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var customer = NewCustomer();

        await host.InScopeAsync(async db =>
        {
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var loaded = await db.Customers.SingleAsync();
            loaded.Address.City = "Shelbyville";
            await db.SaveChangesAsync();
        });

        var modified = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Modified);

        SnapshotJson.Parse(modified.ChangedColumns).EnumerateArray().Select(e => e.GetString())
            .ShouldBe(["Address.City"]);

        var oldAddress = SnapshotJson.Parse(modified.OldValues).GetProperty("Address");
        var newAddress = SnapshotJson.Parse(modified.NewValues).GetProperty("Address");
        oldAddress.GetProperty("City").GetString().ShouldBe("Springfield");
        newAddress.GetProperty("City").GetString().ShouldBe("Shelbyville");
        modified.MetadataJson.ShouldBeNull("the original values were genuinely loaded");
    }

    [Fact]
    public async Task A_change_to_a_nested_complex_property_is_audited_with_its_path()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Customers.Add(NewCustomer());
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var loaded = await db.Customers.SingleAsync();
            loaded.Address.Geo.Latitude = 9.25;
            await db.SaveChangesAsync();
        });

        var modified = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Modified);

        SnapshotJson.Parse(modified.ChangedColumns).EnumerateArray().Select(e => e.GetString())
            .ShouldBe(["Address.Geo.Latitude"]);
        SnapshotJson.Parse(modified.OldValues).GetProperty("Address").GetProperty("Geo")
            .GetProperty("Latitude").GetDouble().ShouldBe(1.5);
        SnapshotJson.Parse(modified.NewValues).GetProperty("Address").GetProperty("Geo")
            .GetProperty("Latitude").GetDouble().ShouldBe(9.25);
    }

    [Fact]
    public async Task Complex_values_appear_in_Added_and_Deleted_snapshots_with_masking_applied()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var customer = NewCustomer();

        await host.InScopeAsync(async db =>
        {
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            db.Customers.Remove(await db.Customers.SingleAsync());
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        var added = SnapshotJson.Parse(records.Single(r => r.Action == AuditAction.Added).NewValues);
        var deleted = SnapshotJson.Parse(records.Single(r => r.Action == AuditAction.Deleted).OldValues);

        foreach (var snapshot in new[] { added, deleted })
        {
            var address = snapshot.GetProperty("Address");
            address.GetProperty("Street").GetString().ShouldBe("1 Main St");
            address.GetProperty("DoorCode").GetString().ShouldBe("***");
            snapshot.GetProperty("Phones")[0].GetProperty("Number").GetString().ShouldBe("555-0100");
        }

        records.ShouldAllBe(r => !(r.NewValues ?? string.Empty).Contains("4321") && !(r.OldValues ?? string.Empty).Contains("4321"));
    }

    [Fact]
    public async Task A_change_to_a_masked_complex_member_is_visible_but_its_value_is_not()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Customers.Add(NewCustomer());
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var loaded = await db.Customers.SingleAsync();
            loaded.Address.DoorCode = "9999";
            await db.SaveChangesAsync();
        });

        var modified = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Modified);

        modified.ChangedColumns!.ShouldContain("Address.DoorCode");
        modified.OldValues!.ShouldNotContain("4321");
        modified.NewValues!.ShouldNotContain("9999");
    }

    [Fact]
    public async Task A_change_to_a_complex_collection_is_audited_with_before_and_after_elements()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Customers.Add(NewCustomer());
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var loaded = await db.Customers.SingleAsync();
            loaded.Phones.Add(new Phone { Kind = "home", Number = "555-0199" });
            await db.SaveChangesAsync();
        });

        var modified = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Modified);

        modified.ChangedColumns!.ShouldContain("Phones");
        SnapshotJson.Parse(modified.OldValues).GetProperty("Phones").GetArrayLength().ShouldBe(1);

        var newPhones = SnapshotJson.Parse(modified.NewValues).GetProperty("Phones");
        newPhones.GetArrayLength().ShouldBe(2);
        newPhones[1].GetProperty("Number").GetString().ShouldBe("555-0199");
    }
}
