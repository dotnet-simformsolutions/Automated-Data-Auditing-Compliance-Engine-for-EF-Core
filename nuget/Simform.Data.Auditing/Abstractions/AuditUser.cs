namespace Simform.Data.Auditing;

/// <summary>
/// The user an audited change is attributed to.
/// </summary>
/// <param name="UserId">A stable identifier for the user. Required.</param>
/// <param name="UserName">An optional display name.</param>
/// <param name="TenantId">An optional tenant identifier, for multi-tenant applications.</param>
public readonly record struct AuditUser(string UserId, string? UserName = null, string? TenantId = null);
