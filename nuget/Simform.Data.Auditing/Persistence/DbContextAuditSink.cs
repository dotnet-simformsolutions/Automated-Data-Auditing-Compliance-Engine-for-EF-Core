using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace Simform.Data.Auditing;

/// <summary>
/// The default sink: writes audit rows through the audited <see cref="DbContext"/> itself.
/// </summary>
/// <remarks>
/// <para>
/// Using the same context is what keeps the audit write inside the transaction the interceptor
/// opened, with no second connection, no distributed transaction, and no dependency on relational
/// APIs — so the package stays provider-independent.
/// </para>
/// <para>
/// <b>Only the audit rows are written.</b> A nested <c>SaveChanges()</c> would save
/// <em>everything</em> the context is tracking: the business changes a second time when the caller
/// used <c>SaveChanges(acceptAllChangesOnSuccess: false)</c>, and any unrelated pending edits —
/// unaudited — when called from <see cref="AuditedBulkOperations"/>. Instead the rows are handed
/// straight to the provider's <see cref="IDatabase"/>, which executes exactly the entries it is given,
/// and are detached again afterwards whatever the outcome. Nothing else in the change tracker is
/// touched, and no <c>SaveChanges</c> interceptor runs for the write.
/// </para>
/// </remarks>
[AuditScopeIndependent]
public sealed class DbContextAuditSink : IAuditSink
{
    /// <inheritdoc />
    public async ValueTask WriteAsync(
        IReadOnlyList<AuditEntry> records,
        AuditWriteContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var dbContext = context.DbContext;
        var entries = Track(dbContext, records);
        try
        {
            await dbContext.GetService<IDatabase>()
                .SaveChangesAsync(ToUpdateEntries(entries), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Detach(entries);
        }
    }

    /// <inheritdoc />
    public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var dbContext = context.DbContext;
        var entries = Track(dbContext, records);
        try
        {
            dbContext.GetService<IDatabase>().SaveChanges(ToUpdateEntries(entries));
        }
        finally
        {
            Detach(entries);
        }
    }

    private static List<EntityEntry<AuditEntry>> Track(DbContext dbContext, IReadOnlyList<AuditEntry> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        // Tracking the rows as Added is what lets EF build the INSERT commands for them: key, value
        // converters and column mapping all come from the model, exactly as for a normal save.
        var set = dbContext.Set<AuditEntry>();
        var entries = new List<EntityEntry<AuditEntry>>(records.Count);
        try
        {
            for (var i = 0; i < records.Count; i++)
            {
                entries.Add(set.Add(records[i]));
            }
        }
        catch
        {
            Detach(entries);
            throw;
        }

        return entries;
    }

    // IDatabase and IUpdateEntry are the provider-facing contract EF itself saves through. Reaching
    // the update entry behind an EntityEntry needs EF's internal entry type, hence EF1001.
#pragma warning disable EF1001
    private static List<IUpdateEntry> ToUpdateEntries(List<EntityEntry<AuditEntry>> entries)
    {
        var updateEntries = new List<IUpdateEntry>(entries.Count);
        foreach (var entry in entries)
        {
            updateEntries.Add(entry.GetInfrastructure());
        }

        return updateEntries;
    }
#pragma warning restore EF1001

    private static void Detach(List<EntityEntry<AuditEntry>> entries)
    {
        // Audit rows are append-only and never read back through this context, so there is no
        // reason to keep them tracked. Detaching on failure matters more: a row left in the Added
        // state would be inserted by the application's next SaveChanges, recording a change that
        // never happened.
        foreach (var entry in entries)
        {
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
