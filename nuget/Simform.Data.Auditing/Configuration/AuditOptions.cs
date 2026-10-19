using System.Diagnostics.CodeAnalysis;

namespace Simform.Data.Auditing;

/// <summary>
/// Configures how changes are audited. Registered as options and read once per save.
/// </summary>
public sealed class AuditOptions
{
    /// <summary>The configuration section this binds to by convention.</summary>
    public const string SectionName = "Auditing";

    /// <summary>Whether auditing is active. When <see langword="false"/> the interceptor returns immediately.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>What to do when audit records cannot be persisted. Defaults to fail-closed.</summary>
    public AuditFailureMode FailureMode { get; set; } = AuditFailureMode.FailClosed;

    /// <summary>Whether entities are audited by default. Defaults to opt-out.</summary>
    public AuditCaptureMode CaptureMode { get; set; } = AuditCaptureMode.OptOut;

    /// <summary>How much of a modified entity is captured. Defaults to changed properties only.</summary>
    public ModifiedValueCapture ModifiedValues { get; set; } = ModifiedValueCapture.ChangedOnly;

    /// <summary>
    /// Whether shadow properties are captured. Defaults to <see langword="true"/>, because shadow
    /// properties routinely hold the foreign keys and timestamps that explain a change.
    /// </summary>
    public bool IncludeShadowProperties { get; set; } = true;

    /// <summary>Whether concurrency tokens such as row versions are captured. Off by default as noise.</summary>
    public bool IncludeConcurrencyTokens { get; set; }

    /// <summary>Whether table-per-hierarchy discriminator properties are captured. Off by default as noise.</summary>
    public bool IncludeDiscriminators { get; set; }

    /// <summary>How entries for owned types are handled. Defaults to nesting them in the owner.</summary>
    public OwnedEntityHandling OwnedEntities { get; set; } = OwnedEntityHandling.NestInOwner;

    /// <summary>What happens to sensitive values. Defaults to masking rather than omitting.</summary>
    public SensitiveValueBehavior SensitiveBehavior { get; set; } = SensitiveValueBehavior.Mask;

    /// <summary>The text substituted for a masked value.</summary>
    public string MaskText { get; set; } = "***";

    /// <summary>
    /// Maximum captured length of a single property value. Longer values are truncated with a
    /// marker, so one large blob cannot make the audit table outgrow the data it audits.
    /// </summary>
    public int MaxValueLength { get; set; } = 8 * 1024;

    /// <summary>
    /// Property names treated as sensitive, matched case-insensitively. Pre-populated with
    /// <see cref="AuditingDefaults.CommonSensitivePropertyNames"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Safe by default.</b> Audit rows are append-only, so a credential written into one cannot be
    /// taken back out. The list therefore starts with the conventional secret names —
    /// <c>Password</c>, <c>PasswordHash</c>, <c>RefreshToken</c>, <c>AccessToken</c>, <c>Secret</c>,
    /// <c>ApiKey</c> and the rest of <see cref="AuditingDefaults.CommonSensitivePropertyNames"/> — and
    /// any property with one of those names is masked unless the application says otherwise.
    /// Over-masking is visible and fixable; under-masking is neither.
    /// </para>
    /// <para>
    /// Add your own names to the list (<c>o.SensitivePropertyNames.Add("NationalId")</c>). To unmask a
    /// name that is not sensitive in your domain, remove it
    /// (<c>o.SensitivePropertyNames.Remove("Secret")</c>), or <c>Clear()</c> the list to take full
    /// control. Configuration binding adds to the defaults rather than replacing them. Model
    /// configuration (<see cref="AuditMaskedAttribute"/>, <c>IsAuditMasked()</c>) applies regardless
    /// of this list.
    /// </para>
    /// </remarks>
    [SuppressMessage(
        "Usage",
        "CA2227:Collection properties should be read only",
        Justification = "Settable so configuration binding can replace the whole list.")]
    public IList<string> SensitivePropertyNames { get; set; } = [.. AuditingDefaults.CommonSensitivePropertyNames];

    /// <summary>
    /// Entity types never audited, matched case-insensitively against the EF entity type name, the
    /// full CLR type name, or the short CLR type name.
    /// </summary>
    /// <remarks>
    /// Configuration-based equivalent of <see cref="AuditIgnoreAttribute"/> on a type. Useful for
    /// excluding types you do not own, and for turning auditing off for a noisy table without a
    /// redeploy.
    /// </remarks>
    [SuppressMessage(
        "Usage",
        "CA2227:Collection properties should be read only",
        Justification = "Settable so configuration binding can replace the whole list.")]
    public IList<string> IgnoredEntities { get; set; } = [];

    /// <summary>
    /// Properties never captured, matched case-insensitively.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each entry is either a bare property name, which applies to every entity type
    /// (<c>"CreatedBy"</c>), or an entity-qualified name, which applies to one
    /// (<c>"UserAccount.Notes"</c>). The entity part matches the EF entity type name, the full CLR
    /// type name, or the short CLR type name.
    /// </para>
    /// <para>
    /// Excluded properties disappear from snapshots entirely. For secrets prefer
    /// <see cref="SensitivePropertyNames"/>, which masks instead: omitting a property makes a
    /// changed password indistinguishable from an unchanged one.
    /// </para>
    /// </remarks>
    [SuppressMessage(
        "Usage",
        "CA2227:Collection properties should be read only",
        Justification = "Settable so configuration binding can replace the whole list.")]
    public IList<string> IgnoredProperties { get; set; } = [];

    /// <summary>The application or service name recorded on every audit record.</summary>
    public string? SourceName { get; set; }

    /// <summary>Storage mapping options for the audit table.</summary>
    public AuditStorageOptions Storage { get; } = new();

    /// <summary>How snapshots are rendered to JSON.</summary>
    public AuditJsonOptions Json { get; } = new();
}

/// <summary>
/// Provider-neutral storage options for the audit table.
/// </summary>
/// <remarks>
/// Table and schema names, column types and index names are relational concepts, so they are
/// configured through the <c>configure</c> callback on <c>ApplyAuditingConfiguration</c> rather than
/// here — that callback runs in the application, where a provider is present. Keeping them out of
/// this package is what lets it stay provider-independent.
/// </remarks>
public sealed class AuditStorageOptions
{
    /// <summary>Whether to create the recommended indexes. Turn off to manage them yourself.</summary>
    public bool CreateIndexes { get; set; } = true;
}
