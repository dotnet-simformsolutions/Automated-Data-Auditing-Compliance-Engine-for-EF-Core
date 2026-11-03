using Microsoft.EntityFrameworkCore;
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
        }
    }
}
