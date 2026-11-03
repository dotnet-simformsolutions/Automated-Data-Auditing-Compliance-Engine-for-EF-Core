using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Redaction;

/// <summary>
/// Sensitive-property handling: both required mechanisms (attribute-based and
/// configuration-based exclusion), the mask/omit distinction, that nothing is excluded by name
/// unless the application asked for it, and that exclusion holds across every entity state.
/// </summary>
public sealed class SensitivePropertyTests
{
    // ---- The "no blind exclusion" contract ------------------------------------------------------

    [Fact]
    public async Task With_no_configuration_common_secret_names_are_masked()
    {
        // Safe by default: audit rows are immutable, so a credential written into one can never be
        // removed. RefreshToken carries no attribute and no model configuration on this entity —
        // the default name list alone masks it.
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RefreshToken = "rt-secret" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.StringOrNull(record.NewValues, "RefreshToken").ShouldBe("***");
        SnapshotJson.StringOrNull(record.NewValues, "UserName").ShouldBe("jo");
    }

    [Fact]
    public async Task A_name_the_convention_catches_can_be_unmasked_with_the_allow_list()
    {
        // Removing "RefreshToken" from the list is not enough on its own any more: the word "Token"
        // still matches. The allow-list is the explicit, exact-name way out.
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.NonSensitivePropertyNames.Add("RefreshToken"));

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RefreshToken = "not-a-secret-here" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.StringOrNull(record.NewValues, "RefreshToken").ShouldBe("not-a-secret-here");
    }

    [Fact]
    public async Task The_preset_restores_the_common_secret_names_after_the_list_is_replaced()
    {
        await using var host = await AuditingTestHost.CreateAsync(options =>
        {
            options.SensitivePropertyNames = ["NationalId"];
            options.UseCommonSensitivePropertyNames();
        });

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RefreshToken = "rt-secret" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.StringOrNull(record.NewValues, "RefreshToken").ShouldBe("***");
        record.NewValues!.ShouldNotContain("rt-secret");

        // The preset must not sweep up ordinary properties along with the secrets.
        SnapshotJson.StringOrNull(record.NewValues, "UserName").ShouldBe("jo");
    }

    [Fact]
    public async Task Custom_sensitive_names_are_honoured_once_explicitly_configured()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.SensitivePropertyNames = ["UserName"]);

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RefreshToken = "rt" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.StringOrNull(record.NewValues, "UserName").ShouldBe("***");

        // RefreshToken was not named in this test's list, so — consistent with the same contract —
        // it is not masked either. Only what was explicitly named is protected.
        SnapshotJson.StringOrNull(record.NewValues, "RefreshToken").ShouldBe("rt");
    }

    // ---- Mechanism 1: attribute-based exclusion --------------------------------------------------

    [Fact]
    public async Task AuditMasked_attribute_masks_the_value_but_keeps_the_property_visible()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RecoveryCode = "RC-999" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        // Account.RecoveryCode carries [AuditMasked] directly — an explicit, per-property statement,
        // not name matching, so it applies with zero configuration.
        SnapshotJson.StringOrNull(record.NewValues, "RecoveryCode").ShouldBe("***");
        record.NewValues!.ShouldNotContain("RC-999");
    }

    [Fact]
    public async Task AuditIgnore_attribute_omits_the_property_entirely()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", InternalRating = "should-never-appear" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.Has(record.NewValues, "InternalRating").ShouldBeFalse();
        record.NewValues!.ShouldNotContain("should-never-appear");
    }

    // ---- Mechanism 2: configuration-based exclusion ------------------------------------------------

    [Fact]
    public async Task Property_masked_by_model_configuration_never_leaks_its_value()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", PasswordHash = "super-secret-hash" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        // Configured in TestDbContext via entity.Property(e => e.PasswordHash).IsAuditMasked() — the
        // model-configuration route into the same mechanism the attribute uses.
        SnapshotJson.StringOrNull(record.NewValues, "PasswordHash").ShouldBe("***");
        record.NewValues!.ShouldNotContain("super-secret-hash");
    }

    [Fact]
    public async Task Property_excluded_by_model_configuration_is_absent_entirely()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", Notes = "should-not-appear" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        // Configured via entity.Property(e => e.Notes).IsAuditIgnored() in TestDbContext.
        SnapshotJson.Has(record.NewValues, "Notes").ShouldBeFalse();
        record.NewValues!.ShouldNotContain("should-not-appear");
    }

    [Fact]
    public async Task IgnoredProperties_configuration_omits_a_property_by_name()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredProperties = ["UserName"]);

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "should-not-appear" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.Has(record.NewValues, "UserName").ShouldBeFalse();
        record.NewValues!.ShouldNotContain("should-not-appear");
    }

    // ---- Mask vs. omit ------------------------------------------------------------------------------

    [Fact]
    public async Task A_password_change_is_still_visible_as_a_change()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = id, UserName = "jo", PasswordHash = "old-hash" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == id);
            account.PasswordHash = "new-hash";
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        var modified = records.Single(r => r.Action == AuditAction.Modified);

        // This is why masking beats omitting for secrets: the security-relevant event is still
        // auditable, while neither the old nor the new value is stored.
        modified.ChangedColumns!.ShouldContain("PasswordHash");
        SnapshotJson.StringOrNull(modified.OldValues, "PasswordHash").ShouldBe("***");
        SnapshotJson.StringOrNull(modified.NewValues, "PasswordHash").ShouldBe("***");
        modified.OldValues!.ShouldNotContain("old-hash");
        modified.NewValues!.ShouldNotContain("new-hash");
    }

    [Fact]
    public async Task Omit_behaviour_drops_a_configured_sensitive_property_completely()
    {
        await using var host = await AuditingTestHost.CreateAsync(options =>
        {
            options.SensitivePropertyNames = ["RefreshToken"];
            options.SensitiveBehavior = SensitiveValueBehavior.Omit;
        });

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo", RefreshToken = "rt" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        SnapshotJson.Has(record.NewValues, "RefreshToken").ShouldBeFalse();
        SnapshotJson.Has(record.NewValues, "UserName").ShouldBeTrue();
    }

    // ---- Exclusion holds across every entity state ---------------------------------------------------

    [Fact]
    public async Task Exclusion_holds_for_Added_Modified_and_Deleted()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.SensitivePropertyNames = ["RefreshToken"]);

        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = id, UserName = "jo", RefreshToken = "rt-added" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == id);
            account.RefreshToken = "rt-modified";
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == id);
            db.Accounts.Remove(account);
            await db.SaveChangesAsync();
        });

        var records = await host.GetAuditEntriesAsync();
        records.Count.ShouldBe(3);

        var added = records.Single(r => r.Action == AuditAction.Added);
        SnapshotJson.StringOrNull(added.NewValues, "RefreshToken").ShouldBe("***");
        added.NewValues!.ShouldNotContain("rt-added");

        var modified = records.Single(r => r.Action == AuditAction.Modified);
        SnapshotJson.StringOrNull(modified.OldValues, "RefreshToken").ShouldBe("***");
        SnapshotJson.StringOrNull(modified.NewValues, "RefreshToken").ShouldBe("***");
        modified.OldValues!.ShouldNotContain("rt-added");
        modified.NewValues!.ShouldNotContain("rt-modified");

        // The state that is easiest to get wrong: a deleted entry's key must be captured before the
        // entry detaches (see PERSISTENCE.md), but its sensitive values still must not leak into that
        // pre-detach capture.
        var deleted = records.Single(r => r.Action == AuditAction.Deleted);
        deleted.NewValues.ShouldBeNull();
        SnapshotJson.StringOrNull(deleted.OldValues, "RefreshToken").ShouldBe("***");
        deleted.OldValues!.ShouldNotContain("rt-modified");
    }

    [Fact]
    public async Task An_ignored_property_never_appears_in_any_state_including_Deleted()
    {
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.IgnoredProperties = ["Notes"]);

        var id = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = id, UserName = "jo", Notes = "secret-notes" });
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == id);
            db.Accounts.Remove(account);
            await db.SaveChangesAsync();
        });

        var deleted = (await host.GetAuditEntriesAsync()).Single(r => r.Action == AuditAction.Deleted);

        SnapshotJson.Has(deleted.OldValues, "Notes").ShouldBeFalse();
        deleted.OldValues!.ShouldNotContain("secret-notes");
    }

    // ---- Boundaries worth pinning down with a test, not just a comment -------------------------------

    [Fact]
    public async Task A_primary_key_configured_as_sensitive_is_masked_in_the_snapshot_but_not_in_EntityId()
    {
        // A deliberate exception, not an oversight: EntityId/EntityKeyJson are read directly off the
        // entity, independent of the redaction pipeline, because a masked key would leave the audit
        // record unable to say which row it is about. Applications must not use a secret as a
        // primary key if that value should never appear anywhere in the audit trail — see
        // docs/SENSITIVE-DATA.md.
        await using var host = await AuditingTestHost.CreateAsync(
            options => options.SensitivePropertyNames = ["Code"]);

        await host.InScopeAsync(async db =>
        {
            db.CodedItems.Add(new CodedItem { Code = "SECRET-KEY-1", Description = "d" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("CodedItem");

        record.EntityId.ShouldBe("SECRET-KEY-1");
        SnapshotJson.StringOrNull(record.NewValues, "Code").ShouldBe("***");
    }

    [Fact]
    public async Task Metadata_enrichers_are_not_passed_through_the_redaction_pipeline()
    {
        // Documents a real boundary: IAuditMetadataEnricher writes to MetadataJson directly and is
        // never checked against SensitivePropertyNames, [AuditIgnore] or IgnoredProperties — those
        // all operate on the entity snapshot, not on enricher-supplied context. An enricher that
        // pulls a sensitive value into metadata bypasses every mechanism in this file.
        await using var host = await AuditingTestHost.CreateAsync(
            configureServices: services => services.AddScoped<IAuditMetadataEnricher, LeakyEnricher>());

        await host.InScopeAsync(async db =>
        {
            db.Accounts.Add(new Account { Id = Guid.CreateVersion7(), UserName = "jo" });
            await db.SaveChangesAsync();
        });

        var record = await host.GetSingleRecordAsync("Account");

        record.MetadataJson.ShouldNotBeNull();
        record.MetadataJson.ShouldContain("not-redacted");
    }

    private sealed class LeakyEnricher : IAuditMetadataEnricher
    {
        public void Enrich(EntityEntry entry, AuditAction action, IDictionary<string, object?> metadata) =>
            metadata["debugValue"] = "not-redacted";
    }
}
