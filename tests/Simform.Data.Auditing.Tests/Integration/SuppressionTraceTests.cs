using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;
using Simform.Data.Auditing.Interception;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// The escape hatches stay observable: a suppressed save is logged, a row imported under
/// suppression is labelled, and an untrusted inbound correlation header is not adopted.
/// </summary>
public sealed class SuppressionTraceTests
{
    [Fact]
    public async Task A_save_skipped_by_the_suppression_scope_logs_a_warning()
    {
        await using var host = await ContextHost<EdgeTraceContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            using (AuditSuppressionScope.Enter())
            {
                db.Items.Add(new TraceItem { Name = "seeded" });
                return await db.SaveChangesAsync();
            }
        });

        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
        host.Logs.Events.ShouldContain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1106);
    }

    [Fact]
    public async Task A_suppressed_save_with_nothing_to_save_logs_nothing()
    {
        await using var host = await ContextHost<EdgeTraceContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            using (AuditSuppressionScope.Enter())
            {
                return await db.SaveChangesAsync();
            }
        });

        host.Logs.Events.ShouldNotContain(e => e.EventId.Id == 1106);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"importBatch\":\"2026-11\"}")]
    [InlineData("not json")]
    public async Task A_row_imported_under_suppression_is_labelled_and_keeps_its_metadata(string? metadata)
    {
        await using var host = await ContextHost<EdgeTraceContext>.CreateAsync();

        await host.InScopeAsync(async db =>
        {
            using (AuditSuppressionScope.Enter())
            {
                db.Set<AuditEntry>().Add(new AuditEntry
                {
                    Id = Guid.CreateVersion7(),
                    TimestampUtc = DateTimeOffset.UtcNow,
                    EntityType = "Imported",
                    EntityId = "1",
                    Action = AuditAction.Added,
                    MetadataJson = metadata,
                });
                return await db.SaveChangesAsync();
            }
        });

        var stored = JsonDocument.Parse((await host.GetAuditEntriesAsync()).Single().MetadataJson!).RootElement;
        stored.GetProperty(AuditImmutabilityInterceptor.ImportedMetadataKey).GetBoolean().ShouldBeTrue();

        if (metadata == "{\"importBatch\":\"2026-11\"}")
        {
            stored.GetProperty("importBatch").GetString().ShouldBe("2026-11");
        }
        else if (metadata is not null)
        {
            stored.GetProperty("originalMetadata").GetString().ShouldBe(metadata);
        }
    }

    [Fact]
    public async Task Pipeline_written_rows_are_not_labelled_as_imported()
    {
        await using var host = await ContextHost<EdgeTraceContext>.CreateAsync();

        await host.InScopeAsync(db =>
        {
            db.Items.Add(new TraceItem { Name = "normal" });
            return db.SaveChangesAsync();
        });

        ((await host.GetAuditEntriesAsync()).Single().MetadataJson ?? string.Empty)
            .ShouldNotContain(AuditImmutabilityInterceptor.ImportedMetadataKey);
    }

    [Fact]
    public void An_untrusted_inbound_correlation_header_is_not_adopted()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "victim-request-0001";
        var accessor = new HttpContextAccessor { HttpContext = context };

        var trusting = new HttpContextCorrelationIdProvider(
            accessor, Options.Create(new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true }));
        var byDefault = new HttpContextCorrelationIdProvider(accessor, Options.Create(new AspNetCoreAuditOptions()));

        trusting.GetCorrelationId().ShouldBe("victim-request-0001");

        // Distrust is the default: a client cannot choose the id its changes are grouped under.
        new AspNetCoreAuditOptions().TrustInboundCorrelationHeader.ShouldBeFalse();
        byDefault.GetCorrelationId().ShouldNotBe("victim-request-0001");
        byDefault.GetCorrelationId().ShouldBe(context.TraceIdentifier);
    }
}

internal sealed class TraceItem
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

internal sealed class EdgeTraceContext(DbContextOptions<EdgeTraceContext> options) : DbContext(options)
{
    public DbSet<TraceItem> Items => Set<TraceItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyAuditingConfiguration();
}
