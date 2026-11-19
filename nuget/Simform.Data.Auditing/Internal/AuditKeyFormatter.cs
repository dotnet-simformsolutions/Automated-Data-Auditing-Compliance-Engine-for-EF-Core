using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// Renders primary key values into the canonical forms stored on an audit record.
/// </summary>
/// <remarks>
/// The formatting rules are pinned down deliberately. <see cref="AuditEntry.EntityId"/> is indexed
/// and joined against, so if the same key could render two ways the index becomes useless.
/// </remarks>
internal static class AuditKeyFormatter
{
    /// <summary>
    /// Formats the key as a canonical string: the bare value for a single-property key, or
    /// <c>Name=Value|Name=Value</c> in key order for a composite key.
    /// </summary>
    /// <param name="entry">The entry to read key values from.</param>
    /// <param name="keyProperties">The key properties, in key order.</param>
    public static string Format(EntityEntry entry, IReadOnlyList<IProperty> keyProperties) =>
        Format(keyProperties, i => entry.Property(keyProperties[i].Name).CurrentValue);

    /// <summary>
    /// Formats key values supplied directly, in key order — the same canonical form as
    /// <see cref="Format(EntityEntry, IReadOnlyList{IProperty})"/>, so a reader can compute the
    /// <see cref="AuditEntry.EntityId"/> to look up without a tracked entity.
    /// </summary>
    /// <param name="keyProperties">The key properties, in key order.</param>
    /// <param name="valueAt">Returns the value of the key property at the given index.</param>
    public static string Format(IReadOnlyList<IProperty> keyProperties, Func<int, object?> valueAt)
    {
        if (keyProperties.Count == 0)
        {
            return string.Empty;
        }

        if (keyProperties.Count == 1)
        {
            // The common case stays readable and directly joinable.
            return FormatValue(valueAt(0));
        }

        var builder = new StringBuilder(64);
        for (var i = 0; i < keyProperties.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('|');
            }

            Escape(builder, keyProperties[i].Name);
            builder.Append('=');
            Escape(builder, FormatValue(valueAt(i)));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Formats a composite key as a JSON object for machine consumption. Returns
    /// <see langword="null"/> for single-property keys, where the canonical string is enough.
    /// </summary>
    /// <param name="entry">The entry to read key values from.</param>
    /// <param name="keyProperties">The key properties, in key order.</param>
    public static string? FormatJson(EntityEntry entry, IReadOnlyList<IProperty> keyProperties)
    {
        if (keyProperties.Count <= 1)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            // Key JSON deliberately ignores the naming policy: it is an identifier that is
            // indexed and joined against, so it must render the same way every time.
            writer.WriteStartObject();
            foreach (var property in keyProperties)
            {
                writer.WritePropertyName(property.Name);
                AuditJsonSerializer.WriteValue(writer, entry.Property(property.Name).CurrentValue, int.MaxValue);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Formats one key value using invariant, round-trippable rules.
    /// </summary>
    /// <param name="value">The value to format.</param>
    public static string FormatValue(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        Guid g => g.ToString("D", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("O", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToBase64String(bytes),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static void Escape(StringBuilder builder, string value)
    {
        // Separators occurring inside a value would make the composite form ambiguous.
        foreach (var c in value)
        {
            if (c is '\\' or '|' or '=')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }
    }
}
