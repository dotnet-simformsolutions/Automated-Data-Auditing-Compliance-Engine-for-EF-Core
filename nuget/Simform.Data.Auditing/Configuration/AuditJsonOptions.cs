using System.Text.Json;

namespace Simform.Data.Auditing;

/// <summary>
/// Controls how audit snapshots are rendered to JSON.
/// </summary>
/// <remarks>
/// These settings are read once, when the snapshot serializer is constructed, and the
/// resulting <see cref="JsonWriterOptions"/> and <see cref="JsonSerializerOptions"/> are cached for
/// the lifetime of the process. Constructing serializer options per call defeats the internal
/// caching in <c>System.Text.Json</c> and is the classic order-of-magnitude mistake, so the options
/// are deliberately not re-read on the save path.
/// </remarks>
public sealed class AuditJsonOptions
{
    /// <summary>
    /// Whether snapshots are written indented.
    /// </summary>
    /// <remarks>
    /// Off by default. Indentation roughly doubles the stored size for no machine-readable benefit;
    /// turn it on only when a human reads the column directly.
    /// </remarks>
    public bool WriteIndented { get; set; }

    /// <summary>
    /// The naming policy applied to property names in snapshots, or <see langword="null"/> to use
    /// the model's property names unchanged.
    /// </summary>
    /// <remarks>
    /// Defaults to <see langword="null"/> so that a snapshot key matches the model property name
    /// exactly, which is what makes an audit record diffable against the entity it describes. Set
    /// <see cref="JsonNamingPolicy.CamelCase"/> if the records are consumed by a front end that
    /// expects camel case.
    /// </remarks>
    public JsonNamingPolicy? PropertyNamingPolicy { get; set; }

    /// <summary>
    /// Serializer options used for values the fast path does not handle natively — custom value
    /// objects and value-converted types.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see langword="null"/> by default, which keeps the safe fallback: such values are rendered
    /// with their invariant <c>ToString()</c>. That cannot drag an arbitrary object graph into the
    /// audit log, and it cannot cycle.
    /// </para>
    /// <para>
    /// Supplying options opts into real serialization for those values, which is useful for value
    /// objects that deserve structure. If you do, set <see cref="JsonSerializerOptions.MaxDepth"/>
    /// and a <see cref="System.Text.Json.Serialization.ReferenceHandler"/>: a type that reaches back
    /// into the entity graph would otherwise cycle or write an unbounded payload.
    /// </para>
    /// </remarks>
    public JsonSerializerOptions? ValueSerializerOptions { get; set; }
}
