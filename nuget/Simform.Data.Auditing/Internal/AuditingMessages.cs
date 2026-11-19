namespace Simform.Data.Auditing.Internal;

/// <summary>Exception messages shared by more than one throw site.</summary>
internal static class AuditingMessages
{
    public static string SharedInterceptorWithScopedProviders(Type? contextType, IReadOnlyList<string> providerTypes) =>
        $"The DbContext options for {ContextName(contextType)} are built once and shared by every scope "
        + "(AddDbContextPool, AddPooledDbContextFactory, a singleton AddDbContextFactory, or a context "
        + "resolved from the root service provider), so one audit interceptor serves every request. "
        + $"These providers are not marked [AuditScopeIndependent]: {string.Join(", ", providerTypes)}. "
        + "A provider that captures per-scope state would attribute every change to one scope's user. "
        + "Either register the context with AddDbContext (scoped options) or "
        + "AddDbContextFactory(..., ServiceLifetime.Scoped), or make the provider read ambient state "
        + "(IHttpContextAccessor, AuditContext, an AsyncLocal) at call time and mark it "
        + "[AuditScopeIndependent]. See docs/IDENTITY.md, \"DbContext pooling and factories\".";

    private static string ContextName(Type? contextType) => contextType?.Name ?? "this DbContext";
}
