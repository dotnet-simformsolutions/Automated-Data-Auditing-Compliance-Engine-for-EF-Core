using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Simform.Data.Auditing.Interception;

/// <summary>
/// Refuses any attempt to update or delete an existing <see cref="AuditEntry"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the EF-level layer of immutability. It stops accidents made through EF — a stray
/// <c>Update</c>, a cascade delete, and a cleanup script written as
/// <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> against <see cref="AuditEntry"/>, which is rejected
/// when the query is compiled.
/// </para>
/// <para>
/// It cannot see raw SQL (<c>ExecuteSql</c>), other tools or other applications, and it does not
/// stop a compromised application. Production deployments must also deny UPDATE and DELETE on the
/// audit table at the database level (<c>docs/sql/audit-immutability.sql</c>).
/// </para>
/// </remarks>
public sealed class AuditImmutabilityInterceptor : SaveChangesInterceptor
{
    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Guard(eventData.Context);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Guard(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Guard(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries<AuditEntry>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new AuditEntryImmutableException(
                    $"Audit record {entry.Entity.Id} was marked {entry.State}. Audit records are "
                    + "append-only: correcting one means writing a new record, never changing or "
                    + "removing an existing one.");
            }

            // Audit records are produced by the pipeline, never by application code: a row added
            // here outside a sink write would be indistinguishable from a genuine record. Import
            // and migration tooling opts in explicitly with AuditSuppressionScope.
            if (entry.State == EntityState.Added && !AuditSinkWriteScope.IsActive)
            {
                if (!AuditSuppressionScope.IsSuppressed)
                {
                    throw new AuditEntryImmutableException(
                        $"Audit record {entry.Entity.Id} was added by application code. Audit records are "
                        + "written only by the auditing pipeline, so a hand-made one cannot be told apart from "
                        + "a genuine record. Import or migration tooling that must write audit rows directly "
                        + "can do so inside AuditSuppressionScope.Enter().");
                }

                // Allowed, but labelled: an imported row must stay distinguishable from one the
                // pipeline produced, or the escape hatch could be used to forge history unnoticed.
                MarkImported(entry);
            }
        }
    }

    /// <summary>The <c>MetadataJson</c> key stamped on audit rows written inside <see cref="AuditSuppressionScope"/>.</summary>
    public const string ImportedMetadataKey = "importedUnderSuppression";

    private static void MarkImported(EntityEntry<AuditEntry> entry)
    {
        var property = entry.Property(e => e.MetadataJson);
        JsonObject metadata;
        try
        {
            metadata = property.CurrentValue is { Length: > 0 } existing
                ? JsonNode.Parse(existing) as JsonObject ?? new JsonObject { ["originalMetadata"] = existing }
                : [];
        }
        catch (JsonException)
        {
            metadata = new JsonObject { ["originalMetadata"] = property.CurrentValue };
        }

        metadata[ImportedMetadataKey] = true;
        property.CurrentValue = metadata.ToJsonString();
    }
}

/// <summary>
/// Marks the span in which the auditing pipeline hands records to an <see cref="IAuditSink"/>, so a
/// sink that saves them through a context is not mistaken for application code adding audit rows.
/// </summary>
internal static class AuditSinkWriteScope
{
    private static readonly AsyncLocal<bool> Active = new();

    public static bool IsActive => Active.Value;

    /// <summary>Enters the scope; dispose the result to leave it.</summary>
    public static Exit Enter()
    {
        var previous = Active.Value;
        Active.Value = true;
        return new Exit(previous);
    }

    internal readonly struct Exit(bool previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
