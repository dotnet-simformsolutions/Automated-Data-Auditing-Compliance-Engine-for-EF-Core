using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Internal;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// Legal business values never make the audit insert fail: every bounded column is fitted to the
/// length the model declares, deterministically, with the full value kept in the metadata.
/// </summary>
/// <remarks>
/// SQLite does not enforce declared lengths, so these tests assert the stored lengths directly; the
/// SQL Server tier (<c>SqlServerColumnFittingTests</c>) proves the same saves commit where lengths are
/// enforced.
/// </remarks>
public sealed class ColumnFittingTests
{
    [Fact]
    public async Task A_key_longer_than_the_EntityId_column_is_stored_fitted_and_kept_in_full()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var code = new string('k', 300);

        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Add(new LongKeyed { Code = code, Name = "first" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync(nameof(LongKeyed));
        record.EntityId.Length.ShouldBeLessThanOrEqualTo(256);
        record.EntityId.ShouldStartWith(new string('k', 100));
        record.EntityId.ShouldMatch("#~[0-9A-F]{64}$");
        Metadata(record, "fullEntityId").ShouldBe(code);
    }

    [Fact]
    public async Task Every_change_to_a_long_keyed_entity_shares_one_EntityId_and_ForEntity_finds_them()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var code = new string('k', 300);

        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Add(new LongKeyed { Code = code, Name = "first" });
            await db.SaveChangesAsync();
        });
        await host.InScopeAsync(async db =>
        {
            (await db.LongKeyed.SingleAsync()).Name = "second";
            await db.SaveChangesAsync();
        });
        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Remove(await db.LongKeyed.SingleAsync());
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Select(r => r.EntityId).Distinct().Count().ShouldBe(1);

        var found = await host.InScopeAsync(db => db.Set<AuditEntry>().ForEntity<LongKeyed>(db, code).ToListAsync());
        found.Select(r => r.Action).ShouldBe([AuditAction.Added, AuditAction.Modified, AuditAction.Deleted], ignoreOrder: true);
    }

    [Fact]
    public async Task Long_keys_that_share_a_prefix_get_different_EntityIds()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.LongKeyed.Add(new LongKeyed { Code = new string('k', 299) + "1" });
            db.LongKeyed.Add(new LongKeyed { Code = new string('k', 299) + "2" });
            await db.SaveChangesAsync();
        });

        var ids = (await host.GetAuditEntriesAsync()).Select(r => r.EntityId).ToList();
        ids.Count.ShouldBe(2);
        ids.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task A_long_composite_key_is_fitted_and_ForEntity_finds_it_by_its_parts()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var itemCode = new string('c', 300);

        await host.InScopeAsync(async db =>
        {
            db.TenantItems.Add(new TenantItem { TenantId = 7, ItemCode = itemCode, Quantity = 1 });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync(nameof(TenantItem));
        record.EntityId.Length.ShouldBeLessThanOrEqualTo(256);
        Metadata(record, "fullEntityId").ShouldBe($"TenantId=7|ItemCode={itemCode}");

        // The typed key form still fits its own column, so it is kept as-is.
        JsonDocument.Parse(record.EntityKeyJson!).RootElement.GetProperty("ItemCode").GetString().ShouldBe(itemCode);

        var found = await host.InScopeAsync(db => db.Set<AuditEntry>().ForEntity<TenantItem>(db, 7, itemCode).CountAsync());
        found.ShouldBe(1);
    }

    [Fact]
    public async Task Over_long_identity_and_correlation_values_are_fitted_and_kept_in_full()
    {
        var user = new AuditUser(new string('u', 200), new string('n', 300), new string('t', 200));
        var correlation = new string('c', 200);

        await using var host = await AuditingTestHost.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(user));
            services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider(correlation));
        });

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "a" });
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "b" });
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(2);
        foreach (var record in records)
        {
            record.UserId!.Length.ShouldBeLessThanOrEqualTo(128);
            record.UserName!.Length.ShouldBeLessThanOrEqualTo(256);
            record.TenantId!.Length.ShouldBeLessThanOrEqualTo(128);
            record.CorrelationId!.Length.ShouldBeLessThanOrEqualTo(128);

            Metadata(record, "fullUserId").ShouldBe(user.UserId);
            Metadata(record, "fullUserName").ShouldBe(user.UserName);
            Metadata(record, "fullTenantId").ShouldBe(user.TenantId);
            Metadata(record, "fullCorrelationId").ShouldBe(correlation);
        }

        // Deterministic: one logical correlation id still groups the whole save.
        records.Select(r => r.CorrelationId).Distinct().Count().ShouldBe(1);
        records.Select(r => r.UserId).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task Values_that_fit_are_stored_unchanged_and_add_no_metadata()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = id, Label = "short" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync(nameof(Gadget));
        record.EntityId.ShouldBe(id.ToString("D"));
        record.UserName.ShouldBe("Test User");
        record.MetadataJson.ShouldBeNull();
    }

    [Theory]
    [InlineData(100, 80)]
    [InlineData(300, 256)]
    [InlineData(200, 128)]
    public void Fitting_produces_exactly_the_declared_length(int valueLength, int maxLength)
    {
        var fitted = AuditColumnFitter.Fit(new string('x', valueLength), maxLength)!;

        fitted.Length.ShouldBe(maxLength);
        fitted.ShouldMatch("#~[0-9A-F]{64}$");
    }

    [Fact]
    public void Fitting_a_column_too_narrow_for_prefix_and_hash_keeps_the_hash_only()
    {
        AuditColumnFitter.Fit(new string('x', 100), 32)!.ShouldMatch("^[0-9A-F]{32}$");
    }

    [Fact]
    public void Fitting_leaves_short_null_and_unbounded_values_alone()
    {
        const string value = "unchanged";
        AuditColumnFitter.Fit(value, 256).ShouldBeSameAs(value);
        AuditColumnFitter.Fit(value, null).ShouldBeSameAs(value);
        AuditColumnFitter.Fit(null, 4).ShouldBeNull();
    }

    [Fact]
    public void Fitting_never_splits_a_surrogate_pair()
    {
        // 256 - 66 = 190 prefix characters; put an emoji's high surrogate at index 189.
        var value = new string('x', 189) + "\U0001F600" + new string('y', 100);
        var fitted = AuditColumnFitter.Fit(value, 256)!;

        fitted.Length.ShouldBeLessThanOrEqualTo(256);
        char.IsHighSurrogate(fitted[fitted.IndexOf("#~", StringComparison.Ordinal) - 1]).ShouldBeFalse();
    }

    [Fact]
    public void Over_long_key_json_is_stored_as_null_and_kept_in_full()
    {
        Dictionary<string, object?>? metadata = null;
        var json = "{\"Code\":\"" + new string('z', 2000) + "\"}";

        AuditColumnFitter.FitJson(json, 1024, nameof(AuditEntry.EntityKeyJson), ref metadata).ShouldBeNull();
        metadata!["fullEntityKeyJson"].ShouldBe(json);
    }

    private static string? Metadata(AuditEntry record, string key) =>
        JsonDocument.Parse(record.MetadataJson ?? "{}").RootElement.GetProperty(key).GetString();
}
