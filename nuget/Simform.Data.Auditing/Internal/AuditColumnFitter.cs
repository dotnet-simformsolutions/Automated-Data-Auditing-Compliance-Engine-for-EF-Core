using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// The maximum lengths of the bounded <see cref="AuditEntry"/> columns, read from the model the
/// record is about to be written through — so a length overridden in
/// <c>ApplyAuditingConfiguration(configure: ...)</c> is honoured automatically.
/// </summary>
internal sealed class AuditColumnLimits
{
    private static readonly ConditionalWeakTable<IModel, AuditColumnLimits> Cache = new();

    /// <summary>Limits for a model that does not map <see cref="AuditEntry"/> (a custom sink): nothing is fitted.</summary>
    public static readonly AuditColumnLimits Unbounded = new(null);

    private AuditColumnLimits(IEntityType? auditEntry)
    {
        UserId = MaxLength(auditEntry, nameof(AuditEntry.UserId));
        UserName = MaxLength(auditEntry, nameof(AuditEntry.UserName));
        TenantId = MaxLength(auditEntry, nameof(AuditEntry.TenantId));
        EntityType = MaxLength(auditEntry, nameof(AuditEntry.EntityType));
        ClrTypeName = MaxLength(auditEntry, nameof(AuditEntry.ClrTypeName));
        EntityId = MaxLength(auditEntry, nameof(AuditEntry.EntityId));
        EntityKeyJson = MaxLength(auditEntry, nameof(AuditEntry.EntityKeyJson));
        CorrelationId = MaxLength(auditEntry, nameof(AuditEntry.CorrelationId));
        TraceId = MaxLength(auditEntry, nameof(AuditEntry.TraceId));
        Source = MaxLength(auditEntry, nameof(AuditEntry.Source));
    }

    public int? UserId { get; }

    public int? UserName { get; }

    public int? TenantId { get; }

    public int? EntityType { get; }

    public int? ClrTypeName { get; }

    public int? EntityId { get; }

    public int? EntityKeyJson { get; }

    public int? CorrelationId { get; }

    public int? TraceId { get; }

    public int? Source { get; }

    public static AuditColumnLimits For(IModel model) =>
        Cache.GetValue(model, static m => m.FindEntityType(typeof(AuditEntry)) is { } type
            ? new AuditColumnLimits(type)
            : Unbounded);

    private static int? MaxLength(IEntityType? type, string property) =>
        type?.FindProperty(property)?.GetMaxLength();
}

/// <summary>
/// Makes captured values fit their columns, so that a legal business value (a long string key, a
/// long name claim, a long correlation header) can never make the audit insert fail — which, in
/// fail-closed mode, would roll the business write back with it.
/// </summary>
/// <remarks>
/// Values are identifiers that are indexed and joined against, so they are not simply cut: an
/// over-long value keeps a readable prefix followed by <c>#~</c> and the SHA-256 of the whole value.
/// The result is deterministic (the same input always maps to the same stored value, so lookups and
/// grouping keep working), practically collision-free, and within the column. The full original is
/// recorded in <see cref="AuditEntry.MetadataJson"/> under <c>full{Column}</c>, so nothing is lost.
/// </remarks>
internal static class AuditColumnFitter
{
    private const string Separator = "#~";
    private const int HashLength = 64;

    /// <summary>The metadata key the full value of an over-long column is recorded under.</summary>
    public static string MetadataKey(string column) => "full" + column;

    public static string? Fit(string? value, int? maxLength)
    {
        if (value is null || maxLength is not { } max || value.Length <= max)
        {
            return value;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        if (max <= Separator.Length + HashLength)
        {
            return hash[..Math.Max(0, max)];
        }

        var prefix = max - Separator.Length - HashLength;

        // Never cut between the halves of a surrogate pair.
        if (char.IsHighSurrogate(value[prefix - 1]))
        {
            prefix--;
        }

        return string.Concat(value.AsSpan(0, prefix), Separator, hash);
    }

    /// <summary>
    /// Fits <paramref name="value"/> and, when it had to be shortened, records the original under
    /// <c>full{column}</c> in <paramref name="metadata"/>.
    /// </summary>
    public static string? Fit(string? value, int? maxLength, string column, ref Dictionary<string, object?>? metadata)
    {
        var fitted = Fit(value, maxLength);
        if (!ReferenceEquals(fitted, value))
        {
            (metadata ??= [])[MetadataKey(column)] = value;
        }

        return fitted;
    }

    /// <summary>
    /// Fits the values shared by every record of one save or bulk batch. Computed once per batch;
    /// <see cref="FittedBatchValues.Originals"/> is merged into each record's metadata.
    /// </summary>
    public static FittedBatchValues FitBatch(
        AuditColumnLimits limits,
        AuditUser? user,
        string? correlationId,
        string? traceId,
        string? source)
    {
        Dictionary<string, object?>? originals = null;
        return new FittedBatchValues(
            Fit(user?.UserId, limits.UserId, nameof(AuditEntry.UserId), ref originals),
            Fit(user?.UserName, limits.UserName, nameof(AuditEntry.UserName), ref originals),
            Fit(user?.TenantId, limits.TenantId, nameof(AuditEntry.TenantId), ref originals),
            Fit(correlationId, limits.CorrelationId, nameof(AuditEntry.CorrelationId), ref originals),
            Fit(traceId, limits.TraceId, nameof(AuditEntry.TraceId), ref originals),
            Fit(source, limits.Source, nameof(AuditEntry.Source), ref originals),
            originals);
    }

    /// <summary>
    /// Fits the per-record identifier columns and merges the batch's originals, returning the
    /// metadata dictionary to write (or <see langword="null"/> when there is none).
    /// </summary>
    public static FittedRecordValues FitRecord(
        AuditColumnLimits limits,
        in FittedBatchValues batch,
        string entityType,
        string? clrTypeName,
        string entityId,
        string? entityKeyJson,
        Dictionary<string, object?>? metadata)
    {
        if (batch.Originals is not null)
        {
            metadata ??= [];
            foreach (var pair in batch.Originals)
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        return new FittedRecordValues(
            Fit(entityType, limits.EntityType, nameof(AuditEntry.EntityType), ref metadata)!,
            Fit(clrTypeName, limits.ClrTypeName, nameof(AuditEntry.ClrTypeName), ref metadata),
            Fit(entityId, limits.EntityId, nameof(AuditEntry.EntityId), ref metadata)!,
            FitJson(entityKeyJson, limits.EntityKeyJson, nameof(AuditEntry.EntityKeyJson), ref metadata),
            metadata);
    }

    /// <summary>
    /// A JSON column cannot hold a hashed prefix (it may be mapped to a native JSON type), so an
    /// over-long JSON value is stored as <see langword="null"/> and kept in full in the metadata.
    /// </summary>
    public static string? FitJson(string? json, int? maxLength, string column, ref Dictionary<string, object?>? metadata)
    {
        if (json is null || maxLength is not { } max || json.Length <= max)
        {
            return json;
        }

        (metadata ??= [])[MetadataKey(column)] = json;
        return null;
    }
}

/// <summary>Batch-wide values after fitting, plus the originals of any that were shortened.</summary>
internal readonly record struct FittedBatchValues(
    string? UserId,
    string? UserName,
    string? TenantId,
    string? CorrelationId,
    string? TraceId,
    string? Source,
    Dictionary<string, object?>? Originals);

/// <summary>Per-record values after fitting, and the record's final metadata.</summary>
internal readonly record struct FittedRecordValues(
    string EntityType,
    string? ClrTypeName,
    string EntityId,
    string? EntityKeyJson,
    Dictionary<string, object?>? Metadata);
