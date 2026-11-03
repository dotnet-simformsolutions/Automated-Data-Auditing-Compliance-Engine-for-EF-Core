namespace Simform.Data.Auditing;

/// <summary>
/// Excludes a property or an entire entity type from auditing.
/// </summary>
/// <remarks>
/// Model configuration (<c>IsAuditIgnored()</c>) takes precedence over this attribute and is the
/// preferred mechanism, because it also covers shadow properties and keeps auditing concerns out of
/// domain types. This attribute exists for teams that prefer configuration on the entity.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class AuditIgnoreAttribute : Attribute;

/// <summary>
/// Captures the property in audit snapshots but replaces its value with a mask.
/// </summary>
/// <remarks>
/// Preferred over <see cref="AuditIgnoreAttribute"/> for secrets, because it keeps the fact that the
/// value changed visible while keeping the value itself out of the audit log.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AuditMaskedAttribute : Attribute;

/// <summary>
/// Explicitly includes a property or entity type when running in
/// <see cref="AuditCaptureMode.OptIn"/>.
/// </summary>
/// <remarks>Has no effect in the default <see cref="AuditCaptureMode.OptOut"/> mode.</remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class AuditedAttribute : Attribute;
