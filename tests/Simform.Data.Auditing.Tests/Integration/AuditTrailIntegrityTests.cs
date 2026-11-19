using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// Audit records come only from the pipeline, and reading them back is exact.
/// </summary>
public sealed class AuditTrailIntegrityTests
{
    [Fact]
    public async Task Application_code_cannot_add_an_audit_record_through_the_context()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            db.Set<AuditEntry>().Add(new AuditEntry
            {
                Id = Guid.CreateVersion7(),
                TimestampUtc = DateTimeOffset.UtcNow.AddYears(-1),
                UserId = "someone-else",
                EntityType = "Forged",
                EntityId = "1",
                Action = AuditAction.Deleted,
            });

            var error = await Should.ThrowAsync<AuditEntryImmutableException>(() => db.SaveChangesAsync());
            error.Message.ShouldContain("AuditSuppressionScope");
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Synchronous_saves_refuse_hand_made_audit_records_too()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(db =>
        {
            db.Set<AuditEntry>().Add(new AuditEntry { Id = Guid.CreateVersion7(), EntityType = "Forged", EntityId = "1" });
            Should.Throw<AuditEntryImmutableException>(() => db.SaveChanges());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_custom_sink_that_saves_through_the_context_still_works()
    {
        await using var host = await AuditingTestHost.CreateAsync(configureServices: services =>
            services.AddScoped<IAuditSink, SaveChangesSink>());

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "via-custom-sink" });
            await db.SaveChangesAsync();
        });

        (await host.GetAuditEntriesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task History_lookups_match_the_exact_type_not_a_name_suffix()
    {
        await using var host = await AuditingTestHost.CreateAsync();
        var gadgetId = Guid.CreateVersion7();

        await host.InScopeAsync(async db =>
        {
            db.Gadgets.Add(new Gadget { Id = gadgetId, Label = "plain" });
            db.SuperGadgets.Add(new SuperGadget { Id = gadgetId, Label = "super" }); // same key value on purpose
            await db.SaveChangesAsync();
        });

        await host.InScopeAsync(async db =>
        {
            // The pattern this replaces: matches both types.
            (await db.Set<AuditEntry>().CountAsync(a => a.EntityType.EndsWith(nameof(Gadget)))).ShouldBe(2);

            (await db.Set<AuditEntry>().ForEntityType<Gadget>(db).CountAsync()).ShouldBe(1);
            (await db.Set<AuditEntry>().ForEntity<Gadget>(db, gadgetId).SingleAsync()).NewValues!.ShouldContain("plain");
            (await db.Set<AuditEntry>().ForEntity(db, new Gadget { Id = gadgetId }).SingleAsync()).NewValues!.ShouldContain("plain");
            (await db.Set<AuditEntry>().ForEntity<SuperGadget>(db, gadgetId).SingleAsync()).NewValues!.ShouldContain("super");
        });
    }

    [Fact]
    public async Task A_lookup_with_the_wrong_number_of_key_values_is_rejected()
    {
        await using var host = await AuditingTestHost.CreateAsync();

        await host.InScopeAsync(db =>
        {
            Should.Throw<ArgumentException>(() => db.Set<AuditEntry>().ForEntity<TenantItem>(db, 1));
            return Task.CompletedTask;
        });
    }

    /// <summary>Writes the records with an ordinary SaveChanges on the same context.</summary>
    private sealed class SaveChangesSink : IAuditSink
    {
        public async ValueTask WriteAsync(IReadOnlyList<AuditEntry> records, AuditWriteContext context, CancellationToken cancellationToken)
        {
            // Not suppressed and not special-cased: the pipeline's own sink-write scope is what tells
            // the immutability guard these rows are genuine.
            context.DbContext.Set<AuditEntry>().AddRange(records);
            await context.DbContext.SaveChangesAsync(acceptAllChangesOnSuccess: true, cancellationToken);
        }

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
        {
            context.DbContext.Set<AuditEntry>().AddRange(records);
            context.DbContext.SaveChanges();
        }
    }
}
