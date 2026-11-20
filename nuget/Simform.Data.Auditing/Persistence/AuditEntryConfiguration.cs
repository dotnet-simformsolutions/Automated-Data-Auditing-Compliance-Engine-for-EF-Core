using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Simform.Data.Auditing.Persistence;

/// <summary>
/// Maps <see cref="AuditEntry"/>: columns, lengths, indexes and the UTC guarantee.
/// </summary>
/// <remarks>
/// <para>
/// A standalone <see cref="IEntityTypeConfiguration{TEntity}"/> so an application can apply it
/// directly, subclass it, or run it alongside its own configurations via
/// <c>ApplyConfigurationsFromAssembly</c> — rather than being forced through the extension method.
/// </para>
/// <para>
/// Everything here uses provider-neutral EF Core APIs only. Table names, schemas, column types and
/// check constraints are relational concepts and belong in the <c>configure</c> callback on
/// <c>ApplyAuditingConfiguration</c>, which runs in the application where a provider exists.
/// </para>
/// </remarks>
/// <param name="options">Storage options controlling index creation.</param>
public class AuditEntryConfiguration(AuditStorageOptions? options = null) : IEntityTypeConfiguration<AuditEntry>
{
    /// <summary>
    /// Normalises every timestamp to UTC on the way into the database, and marks it as UTC on the
    /// way out.
    /// </summary>
    /// <remarks>
    /// Requirement: timestamps are stored in UTC. A <see cref="DateTimeOffset"/> column can hold any
    /// offset, so without this converter "UTC" would be a convention that any caller writing an
    /// entry directly could break — and a trail whose rows are ordered by inconsistent local times
    /// cannot be reconstructed. The converter makes it a guarantee instead of a habit.
    /// </remarks>
    private static readonly ValueConverter<DateTimeOffset, DateTimeOffset> UtcConverter =
        new(value => value.ToUniversalTime(), value => value.ToUniversalTime());

    /// <summary>The storage options in force.</summary>
    protected AuditStorageOptions Options { get; } = options ?? new AuditStorageOptions();

    /// <inheritdoc />
    public virtual void Configure(EntityTypeBuilder<AuditEntry> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.HasKey(e => e.Id);

        // Ids are generated in application code, sequential in the provider's GUID order (see
        // AuditOptions.IdGeneration), so inserts append and the database must not overwrite the value.
        builder.Property(e => e.Id)
            .ValueGeneratedNever();

        builder.Property(e => e.TimestampUtc)
            .HasConversion(UtcConverter)
            .IsRequired();

        // Identity. Lengths are generous rather than tight: an audit column that silently truncates
        // a subject identifier is worse than a few wasted bytes.
        builder.Property(e => e.UserId).HasMaxLength(128);
        builder.Property(e => e.UserName).HasMaxLength(256);
        builder.Property(e => e.TenantId).HasMaxLength(128);

        // What changed. EntityType is the EF Core entity type name, which stays correct for owned
        // types and TPH hierarchies where the CLR type alone would be ambiguous.
        builder.Property(e => e.EntityType).HasMaxLength(256).IsRequired();
        builder.Property(e => e.ClrTypeName).HasMaxLength(256);

        // EntityId is a canonical string so that int, long, string, Guid and composite keys all fit
        // one indexed column. EntityKeyJson carries the typed form for composite keys.
        builder.Property(e => e.EntityId).HasMaxLength(256).IsRequired();
        builder.Property(e => e.EntityKeyJson).HasMaxLength(1024);

        // Stored as a byte so the column stays narrow; the enum values are fixed and never renumbered.
        builder.Property(e => e.Action).IsRequired();

        // The JSON payloads. Declared explicitly, with no maximum length, so the configuration
        // states the intent rather than leaving it to convention: a snapshot of a wide entity has no
        // sensible fixed length, and AuditOptions.MaxValueLength already bounds each individual
        // value. Providers map an unbounded string to their own large-text type (nvarchar(max),
        // text, jsonb); override it in the configure callback to use a native JSON type.
        builder.Property(e => e.OldValues);
        builder.Property(e => e.NewValues);
        builder.Property(e => e.ChangedColumns);
        builder.Property(e => e.MetadataJson);

        // Grouping and tracing.
        builder.Property(e => e.CorrelationId).HasMaxLength(128);
        builder.Property(e => e.TraceId).HasMaxLength(32);
        builder.Property(e => e.Source).HasMaxLength(128);
        builder.Property(e => e.SchemaVersion).IsRequired();

        if (Options.CreateIndexes)
        {
            ConfigureIndexes(builder);
        }
    }

    /// <summary>
    /// Creates the four indexes, each backing a specific question the trail is asked.
    /// </summary>
    /// <param name="builder">The entity type builder.</param>
    protected virtual void ConfigureIndexes(EntityTypeBuilder<AuditEntry> builder)
    {
        // "What happened to this entity?" — the dominant read pattern. TimestampUtc is the third
        // column so the history comes back ordered without a sort.
        builder.HasIndex(e => new { e.EntityType, e.EntityId, e.TimestampUtc });

        // "What did this user do?" — TimestampUtc trails UserId, so this also serves a lookup by
        // UserId alone and returns it newest-first.
        builder.HasIndex(e => new { e.UserId, e.TimestampUtc });

        // "What happened during this request?" — the grouping the correlation id exists for.
        builder.HasIndex(e => e.CorrelationId);

        // Retention sweeps, partition switching and time-range reporting.
        builder.HasIndex(e => e.TimestampUtc);
    }
}
