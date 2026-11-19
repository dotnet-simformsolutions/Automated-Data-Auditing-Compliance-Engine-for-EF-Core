using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Simform.Data.Auditing.Internal;

namespace Simform.Data.Auditing;

/// <summary>
/// Index-friendly lookups over the audit trail.
/// </summary>
/// <remarks>
/// <para>These compute exactly the <see cref="AuditEntry.EntityType"/> and
/// <see cref="AuditEntry.EntityId"/> values the pipeline stores — the EF entity type name and the
/// canonical key string, including the hashed form an over-long key is stored under — and filter by
/// equality on both, so the <c>(EntityType, EntityId, TimestampUtc)</c> index is used for a seek.</para>
/// <para>Prefer them to matching <see cref="AuditEntry.EntityType"/> by suffix
/// (<c>EndsWith(nameof(Employee))</c>): a suffix match cannot use the index, and it also returns the
/// history of any other type whose name ends the same way (<c>ContractEmployee</c>).</para>
/// </remarks>
public static class AuditEntryQueryExtensions
{
    /// <summary>
    /// Filters to the records of one entity, identified by its primary key values in key order.
    /// </summary>
    /// <typeparam name="TEntity">The audited entity type.</typeparam>
    /// <param name="source">The audit records, typically <c>db.Set&lt;AuditEntry&gt;()</c>.</param>
    /// <param name="context">A context whose model contains <typeparamref name="TEntity"/>.</param>
    /// <param name="keyValues">The key values, in key order (one value for a single-column key).</param>
    /// <returns>The filtered query; order it as needed, e.g. by <see cref="AuditEntry.TimestampUtc"/>.</returns>
    /// <example>
    /// <code>
    /// var history = await db.Set&lt;AuditEntry&gt;()
    ///     .ForEntity&lt;Employee&gt;(db, employeeId)
    ///     .OrderByDescending(a =&gt; a.TimestampUtc)
    ///     .ToListAsync();
    /// </code>
    /// </example>
    public static IQueryable<AuditEntry> ForEntity<TEntity>(
        this IQueryable<AuditEntry> source,
        DbContext context,
        params object?[] keyValues)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keyValues);

        var entityType = FindEntityType<TEntity>(context);
        var key = entityType.FindPrimaryKey()
            ?? throw new ArgumentException($"{entityType.DisplayName()} has no primary key, so it is not audited.", nameof(context));

        if (keyValues.Length != key.Properties.Count)
        {
            throw new ArgumentException(
                $"{entityType.DisplayName()} has a {key.Properties.Count}-part key "
                + $"({string.Join(", ", key.Properties.Select(p => p.Name))}), but {keyValues.Length} value(s) were given.",
                nameof(keyValues));
        }

        return Where(source, context, entityType, AuditKeyFormatter.Format(key.Properties, i => keyValues[i]));
    }

    /// <summary>
    /// Filters to the records of one entity, reading its key from the instance.
    /// </summary>
    /// <typeparam name="TEntity">The audited entity type.</typeparam>
    /// <param name="source">The audit records.</param>
    /// <param name="context">A context whose model contains <typeparamref name="TEntity"/>.</param>
    /// <param name="entity">The entity whose history is wanted; it need not be tracked.</param>
    /// <returns>The filtered query.</returns>
    public static IQueryable<AuditEntry> ForEntity<TEntity>(
        this IQueryable<AuditEntry> source,
        DbContext context,
        TEntity entity)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entity);

        var entityType = FindEntityType<TEntity>(context);
        var key = entityType.FindPrimaryKey()
            ?? throw new ArgumentException($"{entityType.DisplayName()} has no primary key, so it is not audited.", nameof(context));

        var entry = context.Entry(entity);
        return Where(source, context, entityType, AuditKeyFormatter.Format(entry, key.Properties));
    }

    /// <summary>Filters to the records of every entity of one type.</summary>
    /// <typeparam name="TEntity">The audited entity type.</typeparam>
    /// <param name="source">The audit records.</param>
    /// <param name="context">A context whose model contains <typeparamref name="TEntity"/>.</param>
    /// <returns>The filtered query.</returns>
    public static IQueryable<AuditEntry> ForEntityType<TEntity>(
        this IQueryable<AuditEntry> source,
        DbContext context)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(context);

        var typeName = StoredTypeName(context, FindEntityType<TEntity>(context));
        return source.Where(a => a.EntityType == typeName);
    }

    private static IQueryable<AuditEntry> Where(
        IQueryable<AuditEntry> source,
        DbContext context,
        IEntityType entityType,
        string canonicalId)
    {
        var typeName = StoredTypeName(context, entityType);
        var entityId = AuditColumnFitter.Fit(canonicalId, AuditColumnLimits.For(context.Model).EntityId)!;
        return source.Where(a => a.EntityType == typeName && a.EntityId == entityId);
    }

    private static string StoredTypeName(DbContext context, IEntityType entityType) =>
        AuditColumnFitter.Fit(entityType.Name, AuditColumnLimits.For(context.Model).EntityType)!;

    private static IEntityType FindEntityType<TEntity>(DbContext context) =>
        context.Model.FindEntityType(typeof(TEntity))
        ?? throw new ArgumentException(
            $"{typeof(TEntity).Name} is not part of the model for {context.GetType().Name}.",
            nameof(context));
}
