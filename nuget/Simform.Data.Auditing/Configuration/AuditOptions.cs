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

    /// <summary>
    /// Whether a transaction owned by the caller is rolled back when a fail-closed audit write fails
    /// inside it. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the package opens the transaction itself, a fail-closed failure always rolls it back.
    /// When the caller already owns one (<c>BeginTransaction</c> or an ambient
    /// <c>TransactionScope</c>), the business rows are already written inside it by the time the
    /// audit write fails. Without a rollback, a caller that catches <see cref="AuditWriteException"/>
    /// and carries on — a "skip the bad record" import loop, say — would commit those rows with no
    /// audit records, which is exactly what fail-closed exists to prevent.
    /// </para>
    /// <para>
    /// With this on, the caller's transaction is rolled back before the exception is thrown,
    /// including any earlier work in it, and can no longer be committed. Audited bulk operations
    /// behave the same way. Set it to <see langword="false"/> only if the application always rolls
    /// back itself on <see cref="AuditWriteException"/>.
    /// </para>
    /// </remarks>
    public bool RollBackCallerTransactionOnFailure { get; set; } = true;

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
    /// <remarks>
    /// Must be at least <see cref="MinimumMaxValueLength"/>; smaller values are rejected when the
    /// options are first resolved, instead of failing or emptying every audit record later.
    /// </remarks>
    public int MaxValueLength { get; set; } = 8 * 1024;

    /// <summary>The smallest accepted <see cref="MaxValueLength"/>.</summary>
    public const int MinimumMaxValueLength = 16;

    /// <summary>
    /// The most rows a single <see cref="AuditedBulkOperations"/> call may affect, or
    /// <see langword="null"/> (the default) for no limit.
    /// </summary>
    /// <remarks>
    /// Checked after the affected keys are read and before anything is written, so an oversized
    /// operation fails with an <see cref="InvalidOperationException"/> and changes nothing. Memory is
    /// bounded by the chunk size either way; this limit bounds the length of the transaction and the
    /// number of audit rows one call can produce. Must be greater than zero when set.
    /// </remarks>
    public int? BulkOperationMaxRows { get; set; }

    /// <summary>
    /// How <see cref="AuditEntry.Id"/> values are generated. Defaults to
    /// <see cref="AuditIdGeneration.Automatic"/>.
    /// </summary>
    /// <remarks>
    /// Every scheme produces ids that increase in the order the records are created, within one
    /// process, in the order the target database sorts them, so inserts append to a clustered primary
    /// key instead of scattering across it. Databases disagree on how they sort a GUID, which is why
    /// there is more than one scheme. See <see cref="AuditIdGeneration"/>.
    /// </remarks>
    public AuditIdGeneration IdGeneration { get; set; } = AuditIdGeneration.Automatic;

    /// <summary>
    /// Names treated as sensitive, matched by word and case-insensitively. Pre-populated with
    /// <see cref="AuditingDefaults.CommonSensitivePropertyNames"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Safe by default.</b> Audit rows are append-only, so a credential written into one cannot be
    /// taken back out. The list therefore starts with the conventional secret names —
    /// <c>Password</c>, <c>Token</c>, <c>Secret</c>, <c>ApiKey</c>, <c>PrivateKey</c> and the rest of
    /// <see cref="AuditingDefaults.CommonSensitivePropertyNames"/> — and is applied to every audited
    /// property. Over-masking is visible and fixable; under-masking is neither.
    /// </para>
    /// <para>
    /// <b>Matched by word, not by whole name.</b> A property is sensitive when its name contains an
    /// entry as one or more whole words, so <c>Password</c> covers <c>UserPassword</c> and
    /// <c>password_hash</c>, <c>Token</c> covers <c>ResetToken</c>, and <c>ApiKey</c> covers
    /// <c>StripeApiKey</c> and <c>APIKey</c>. Words split at case changes, digits and the separators
    /// <c>_</c>, <c>-</c> and <c>.</c>; <c>Lessons</c> does not match <c>Ssn</c>. Names this
    /// over-masks, such as <c>TokenCount</c>, go in <see cref="NonSensitivePropertyNames"/>.
    /// </para>
    /// <para>
    /// Add your own names to the list (<c>o.SensitivePropertyNames.Add("NationalId")</c>). To unmask a
    /// word that is not sensitive in your domain, remove it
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
    /// Exact property names exempt from <see cref="SensitivePropertyNames"/>, matched
    /// case-insensitively. Empty by default.
    /// </summary>
    /// <remarks>
    /// For names the word match catches but that hold nothing secret, such as <c>TokenCount</c> or
    /// <c>PasswordChangedAt</c>. Only the name convention is overridden: a property marked with
    /// <see cref="AuditMaskedAttribute"/> or <c>IsAuditMasked()</c> stays masked.
    /// </remarks>
    [SuppressMessage(
        "Usage",
        "CA2227:Collection properties should be read only",
        Justification = "Settable so configuration binding can replace the whole list.")]
    public IList<string> NonSensitivePropertyNames { get; set; } = [];

    /// <summary>
    /// Properties masked because of the type that declares them rather than their name, written
    /// <c>"TypeName.PropertyName"</c>. Pre-populated with
    /// <see cref="AuditingDefaults.FrameworkSensitiveProperties"/>.
    /// </summary>
    /// <remarks>
    /// <para>For secrets kept in generically named columns, which no name convention can catch:
    /// ASP.NET Core Identity keeps authenticator keys and recovery codes in
    /// <c>IdentityUserToken.Value</c>, and EF-persisted Data Protection keys live in
    /// <c>DataProtectionKey.Xml</c>.</para>
    /// <para><c>TypeName</c> is a full or short CLR type name, compared case-insensitively against
    /// the declaring type <b>and its base types</b>, ignoring generic arity — so
    /// <c>"Microsoft.AspNetCore.Identity.IdentityUserToken.Value"</c> also covers an
    /// <c>ApplicationUserToken : IdentityUserToken&lt;Guid&gt;</c>. Matched by name, so this package
    /// takes no dependency on the assemblies concerned. The rule follows
    /// <see cref="SensitiveBehavior"/> and is not overridden by <see cref="NonSensitivePropertyNames"/>;
    /// remove the entry to capture the value.</para>
    /// </remarks>
    [SuppressMessage(
        "Usage",
        "CA2227:Collection properties should be read only",
        Justification = "Settable so configuration binding can replace the whole list.")]
    public IList<string> SensitiveEntityProperties { get; set; } = [.. AuditingDefaults.FrameworkSensitiveProperties];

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
