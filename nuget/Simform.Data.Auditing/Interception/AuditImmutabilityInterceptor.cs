using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Simform.Data.Auditing.Interception;

/// <summary>
/// Refuses any attempt to update or delete an existing <see cref="AuditEntry"/>.
/// </summary>
/// <remarks>
/// This is the EF-level layer of immutability. It stops accidents — a stray <c>Update</c>, a cascade
/// delete, a careless cleanup script written against the model. It does not stop a compromised
/// application, which is why production deployments should also deny UPDATE and DELETE on the audit
/// table at the database level.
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
        }
    }
}
