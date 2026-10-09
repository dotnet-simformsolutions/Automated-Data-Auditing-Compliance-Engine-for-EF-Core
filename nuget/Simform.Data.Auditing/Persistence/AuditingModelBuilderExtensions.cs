using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Simform.Data.Auditing;
using Simform.Data.Auditing.Persistence;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Maps the audit table and configures which parts of the model are audited.
/// </summary>
public static class AuditingModelBuilderExtensions
{
    /// <summary>
    /// Maps <see cref="AuditEntry"/> and its indexes. Call this from <c>OnModelCreating</c>.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="options">Optional storage options.</param>
    /// <param name="configure">
    /// Optional provider-specific mapping, applied last. This is where table and schema names,
    /// column types and index names belong.
    /// </param>
    /// <returns>The same builder, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// The mapping here uses only provider-neutral EF Core APIs, which is what keeps this package
    /// free of a dependency on <c>Microsoft.EntityFrameworkCore.Relational</c> and therefore usable
    /// with any provider.
    /// </para>
    /// <para>
    /// Anything relational — <c>ToTable</c>, <c>HasColumnType</c>, <c>HasDatabaseName</c>,
    /// a native <c>json</c> or <c>jsonb</c> column type — goes in <paramref name="configure"/>,
    /// which runs in the application, where a provider is present:
    /// </para>
    /// <code>
    /// modelBuilder.ApplyAuditingConfiguration(configure: audit =>
    /// {
    ///     audit.ToTable("AuditRecords", "dbo");
    ///     audit.Property(a => a.OldValues).HasColumnType("nvarchar(max)");
    /// });
    /// </code>
    /// </remarks>
    public static ModelBuilder ApplyAuditingConfiguration(
        this ModelBuilder modelBuilder,
        AuditStorageOptions? options = null,
        Action<EntityTypeBuilder<AuditEntry>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<AuditEntry>(entity =>
        {
            new AuditEntryConfiguration(options).Configure(entity);

            // Applied last so the application can override anything above, and so relational
            // concerns stay in the application where a provider is present.
            configure?.Invoke(entity);
        });

        return modelBuilder;
    }

    /// <summary>Excludes an entity type from auditing.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static EntityTypeBuilder<TEntity> IsAuditIgnored<TEntity>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(AuditAnnotations.Excluded, true);
        return builder;
    }

    /// <summary>Includes an entity type when running in <see cref="AuditCaptureMode.OptIn"/>.</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static EntityTypeBuilder<TEntity> IsAudited<TEntity>(this EntityTypeBuilder<TEntity> builder)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(AuditAnnotations.Included, true);
        return builder;
    }

    /// <summary>
    /// Excludes a property from audit snapshots entirely.
    /// </summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <remarks>
    /// Prefer <see cref="IsAuditMasked{TProperty}"/> for secrets. Omitting a property makes a changed
    /// password indistinguishable from an unchanged one.
    /// </remarks>
    public static PropertyBuilder<TProperty> IsAuditIgnored<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(AuditAnnotations.Excluded, true);
        return builder;
    }

    /// <summary>Captures the property but replaces its value with a mask.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder<TProperty> IsAuditMasked<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(AuditAnnotations.Masked, true);
        return builder;
    }

    /// <summary>Includes a property when running in <see cref="AuditCaptureMode.OptIn"/>.</summary>
    /// <typeparam name="TProperty">The property type.</typeparam>
    /// <param name="builder">The property builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static PropertyBuilder<TProperty> IsAudited<TProperty>(this PropertyBuilder<TProperty> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.HasAnnotation(AuditAnnotations.Included, true);
        return builder;
    }

    /// <summary>
    /// Excludes a shadow property from audit snapshots, by name.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity type builder.</param>
    /// <param name="propertyName">The shadow property name.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static EntityTypeBuilder<TEntity> PropertyIsAuditIgnored<TEntity>(
        this EntityTypeBuilder<TEntity> builder,
        string propertyName)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Property<object>(propertyName).HasAnnotation(AuditAnnotations.Excluded, true);
        return builder;
    }
}
