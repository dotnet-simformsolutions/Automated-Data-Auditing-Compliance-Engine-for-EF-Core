using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// A marker written in place of a real value.
/// </summary>
/// <param name="text">The text to emit.</param>
internal sealed class AuditValueMarker(string text)
{
    /// <summary>The text emitted in the snapshot.</summary>
    public string Text { get; } = text;
}

/// <summary>Markers used in place of values that are not captured verbatim.</summary>
internal static class AuditValueMarkers
{
    /// <summary>Written when a value could not be serialized, so one bad property does not cost the record.</summary>
    public static readonly AuditValueMarker SerializationFailed = new("<serialization-failed>");
}

/// <summary>
/// An entity snapshot, accumulated before serialization.
/// </summary>
/// <remarks>
/// Uses ordered lists rather than dictionaries: no hashing, lower allocation, and the property order
/// in the JSON matches the model order, which makes diffing two records by eye practical.
/// </remarks>
internal sealed class EntitySnapshot
{
    /// <summary>Scalar property values, in model order.</summary>
    public List<KeyValuePair<string, object?>> Scalars { get; } = [];

    /// <summary>Nested snapshots for owned reference navigations and complex properties.</summary>
    public List<KeyValuePair<string, EntitySnapshot?>> Owned { get; } = [];

    /// <summary>Snapshots of each element of a complex collection, in collection order.</summary>
    public List<KeyValuePair<string, List<EntitySnapshot?>?>> Collections { get; } = [];

    /// <summary>Whether anything was captured.</summary>
    public bool IsEmpty => Scalars.Count == 0 && Owned.Count == 0 && Collections.Count == 0;
}

/// <summary>
/// Serializes audit snapshots to JSON.
/// </summary>
/// <remarks>
/// Registered as a singleton. The writer and serializer options are resolved once here, never per
/// call — building <see cref="JsonSerializerOptions"/> per call defeats the internal caching in
/// <c>System.Text.Json</c>.
/// </remarks>
/// <param name="options">The auditing options supplying <see cref="AuditOptions.Json"/>.</param>
public sealed class AuditJsonSerializer(IOptions<AuditOptions> options)
{
    private readonly AuditJsonOptions _json = options.Value.Json;

    private readonly JsonWriterOptions _writerOptions = new()
    {
        Indented = options.Value.Json.WriteIndented,
        SkipValidation = true,
    };

    /// <summary>Serializes a snapshot to a JSON object string.</summary>
    /// <param name="snapshot">The snapshot to write.</param>
    /// <param name="maxValueLength">The per-value truncation limit.</param>
    internal string Write(EntitySnapshot snapshot, int maxValueLength)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            WriteSnapshot(writer, snapshot, maxValueLength);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Serializes a list of names to a JSON array string.</summary>
    /// <param name="names">The names to write.</param>
    internal string WriteNames(IReadOnlyList<string> names)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            writer.WriteStartArray();
            for (var i = 0; i < names.Count; i++)
            {
                writer.WriteStringValue(names[i]);
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Serializes a metadata bag to a JSON object string.</summary>
    /// <param name="metadata">The metadata to write.</param>
    /// <param name="maxValueLength">The per-value truncation limit.</param>
    internal string WriteMetadata(IReadOnlyDictionary<string, object?> metadata, int maxValueLength)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            writer.WriteStartObject();
            foreach (var pair in metadata)
            {
                writer.WritePropertyName(pair.Key);
                WriteValue(writer, pair.Value, maxValueLength, _json.ValueSerializerOptions);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private void WriteSnapshot(Utf8JsonWriter writer, EntitySnapshot snapshot, int maxValueLength)
    {
        writer.WriteStartObject();

        foreach (var scalar in snapshot.Scalars)
        {
            writer.WritePropertyName(PropertyName(scalar.Key));
            WriteValue(writer, scalar.Value, maxValueLength, _json.ValueSerializerOptions);
        }

        foreach (var owned in snapshot.Owned)
        {
            writer.WritePropertyName(PropertyName(owned.Key));
            if (owned.Value is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                WriteSnapshot(writer, owned.Value, maxValueLength);
            }
        }

        foreach (var collection in snapshot.Collections)
        {
            writer.WritePropertyName(PropertyName(collection.Key));
            if (collection.Value is null)
            {
                writer.WriteNullValue();
                continue;
            }

            writer.WriteStartArray();
            foreach (var element in collection.Value)
            {
                if (element is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    WriteSnapshot(writer, element, maxValueLength);
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Writes a single value, dispatching on type so common cases avoid the reflection-based
    /// serializer entirely.
    /// </summary>
    /// <param name="writer">The writer to write to.</param>
    /// <param name="value">The value to write.</param>
    /// <param name="maxValueLength">The truncation limit for strings and byte arrays.</param>
    /// <param name="valueSerializerOptions">
    /// Options for serializing types the fast path does not handle. <see langword="null"/> keeps the
    /// safe invariant <c>ToString()</c> rendering (collections are written as JSON arrays either way).
    /// </param>
    /// <param name="depth">Collection nesting depth of <paramref name="value"/>; 0 for a property value.</param>
    internal static void WriteValue(
        Utf8JsonWriter writer,
        object? value,
        int maxValueLength,
        JsonSerializerOptions? valueSerializerOptions = null,
        int depth = 0)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case AuditValueMarker marker:
                writer.WriteStringValue(marker.Text);
                break;
            case string s:
                writer.WriteStringValue(Truncate(s, maxValueLength));
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case short sh:
                writer.WriteNumberValue(sh);
                break;
            case byte by:
                writer.WriteNumberValue(by);
                break;
            case decimal d:
                writer.WriteNumberValue(d);
                break;
            // JSON has no NaN or Infinity, and Utf8JsonWriter throws on them. They are legal values
            // on SQLite, PostgreSQL and others, so they are recorded as strings ("NaN", "Infinity",
            // "-Infinity") rather than allowed to fail the save.
            case double db when !double.IsFinite(db):
                writer.WriteStringValue(db.ToString(CultureInfo.InvariantCulture));
                break;
            case double db:
                writer.WriteNumberValue(db);
                break;
            case float f when !float.IsFinite(f):
                writer.WriteStringValue(f.ToString(CultureInfo.InvariantCulture));
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case Guid g:
                writer.WriteStringValue(g);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt);
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                break;
            case DateOnly or TimeOnly or TimeSpan:
                writer.WriteStringValue(AuditKeyFormatter.FormatValue(value));
                break;
            case byte[] bytes when bytes.Length > maxValueLength:
                // Same marker as a truncated string, plus the original length, so a cut blob can
                // never be mistaken for a genuinely shorter one.
                writer.WriteStringValue(string.Concat(
                    Convert.ToBase64String(bytes.AsSpan(0, Math.Max(0, maxValueLength))),
                    TruncationMarker,
                    "(",
                    bytes.Length.ToString(CultureInfo.InvariantCulture),
                    " bytes)"));
                break;
            case byte[] bytes:
                writer.WriteStringValue(Convert.ToBase64String(bytes));
                break;
            case Enum e:
                writer.WriteStringValue(e.ToString());
                break;
            default:
                WriteFallback(writer, value, maxValueLength, valueSerializerOptions, depth);
                break;
        }
    }

    private string PropertyName(string name) =>
        _json.PropertyNamingPolicy?.ConvertName(name) ?? name;

    private static void WriteFallback(
        Utf8JsonWriter writer,
        object value,
        int maxValueLength,
        JsonSerializerOptions? valueSerializerOptions,
        int depth)
    {
        if (valueSerializerOptions is not null)
        {
            // Opt-in: the caller has asked for real serialization of custom value types and has
            // taken responsibility for depth and cycle handling in the options they supplied.
            try
            {
                JsonSerializer.Serialize(writer, value, value.GetType(), valueSerializerOptions);
                return;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                writer.WriteStringValue(AuditValueMarkers.SerializationFailed.Text);
                return;
            }
        }

        // Primitive collections (List<string>, int[], ...) are first-class EF Core properties. They
        // do not override ToString(), so without this they would be recorded as their type name.
        if (value is System.Collections.IEnumerable items)
        {
            WriteCollection(writer, items, maxValueLength, valueSerializerOptions, depth);
            return;
        }

        // Value converters and custom CLR types land here. Rendering via the invariant formatter
        // keeps the output stable and avoids dragging an arbitrary object graph into the log.
        string? text;
        try
        {
            text = value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : value.ToString();
        }
#pragma warning disable CA1031 // Any exception from arbitrary user code must not fail the save.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // One awkward property must not cost the whole audit record — or, fail-closed, the
            // business write it describes.
            text = null;
        }

        writer.WriteStringValue(text is null
            ? AuditValueMarkers.SerializationFailed.Text
            : Truncate(text, maxValueLength));
    }

    /// <summary>Deepest collection nesting written before a value is marked unserializable.</summary>
    private const int MaxCollectionDepth = 8;

    private static void WriteCollection(
        Utf8JsonWriter writer,
        System.Collections.IEnumerable items,
        int maxValueLength,
        JsonSerializerOptions? valueSerializerOptions,
        int depth)
    {
        // maxValueLength bounds the whole value, as it does for a string: the array's JSON text,
        // brackets and commas included, stays within maxValueLength characters, plus the truncation
        // marker when elements were dropped. Elements are kept whole, in order, until the next one
        // would not fit; the rest are only counted, so a cut collection says how long it really was.
        // The array is built in a buffer and copied out only once complete, so a collection that
        // throws part-way cannot leave a half-written array behind.
        if (depth >= MaxCollectionDepth)
        {
            writer.WriteStringValue(AuditValueMarkers.SerializationFailed.Text);
            return;
        }

        var elementOptions = new JsonWriterOptions { Encoder = writer.Options.Encoder, SkipValidation = true };
        var array = new ArrayBufferWriter<byte>();
        try
        {
            var element = new ArrayBufferWriter<byte>();
            var used = 2; // "[" and "]"
            var kept = 0;
            var total = 0;
            var full = false;

            using (var arrayWriter = new Utf8JsonWriter(array, elementOptions))
            {
                arrayWriter.WriteStartArray();
                foreach (var item in items)
                {
                    total++;
                    if (full)
                    {
                        continue;
                    }

                    element.ResetWrittenCount();
                    using (var elementWriter = new Utf8JsonWriter(element, elementOptions))
                    {
                        WriteValue(elementWriter, item, maxValueLength, valueSerializerOptions, depth + 1);
                    }

                    var length = Encoding.UTF8.GetCharCount(element.WrittenSpan) + (kept > 0 ? 1 : 0);
                    if (used + length > maxValueLength)
                    {
                        full = true;
                        continue;
                    }

                    arrayWriter.WriteRawValue(element.WrittenSpan, skipInputValidation: true);
                    used += length;
                    kept++;
                }

                if (total > kept)
                {
                    arrayWriter.WriteStringValue(string.Concat(
                        TruncationMarker, "(", total.ToString(CultureInfo.InvariantCulture), " items)"));
                }

                arrayWriter.WriteEndArray();
            }
        }
#pragma warning disable CA1031 // Any exception from arbitrary user code must not fail the save.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            writer.WriteStringValue(AuditValueMarkers.SerializationFailed.Text);
            return;
        }

        writer.WriteRawValue(array.WrittenSpan, skipInputValidation: true);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        // Never cut between the halves of a surrogate pair: a lone high surrogate is not valid
        // UTF-16 and would be stored as U+FFFD.
        var cut = Math.Max(0, maxLength);
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return string.Concat(value.AsSpan(0, cut), TruncationMarker);
    }

    private const string TruncationMarker = "…[truncated]";
}
