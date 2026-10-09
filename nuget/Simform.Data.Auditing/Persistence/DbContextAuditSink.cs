using Microsoft.EntityFrameworkCore;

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
/// The nested save is wrapped in an <see cref="AuditSuppressionScope"/> so it cannot re-enter the
/// interceptor. That is belt and braces: audit record types are already excluded when their plan is
/// built, so even an unguarded save would produce nothing.
/// </para>
/// </remarks>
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
        AddRecords(dbContext, records);

        using (AuditSuppressionScope.Enter())
        {
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var dbContext = context.DbContext;
        AddRecords(dbContext, records);

        using (AuditSuppressionScope.Enter())
        {
            dbContext.SaveChanges();
        }
    }

    private static void AddRecords(DbContext dbContext, IReadOnlyList<AuditEntry> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var set = dbContext.Set<AuditEntry>();
        for (var i = 0; i < records.Count; i++)
        {
            set.Add(records[i]);
        }
    }
}
