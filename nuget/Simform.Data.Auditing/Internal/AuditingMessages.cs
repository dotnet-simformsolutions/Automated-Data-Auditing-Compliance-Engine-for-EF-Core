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

    public static string SaveChangesInterceptorsAfterAuditing(Type? contextType, IReadOnlyList<string> interceptorTypes) =>
        $"{ContextName(contextType)} has SaveChanges interceptors registered after the auditing "
        + $"interceptor: {string.Join(", ", interceptorTypes)}. The auditing interceptor opens its "
        + "transaction in SavingChanges, so it must be the last SaveChanges interceptor to run: EF Core "
        + "reports no failure when a later one throws there, which would leave the transaction open on "
        + "the context and silently roll back whatever the context does next, and a later one that "
        + "suppresses the save would leave audit records describing changes that were never made. "
        + "Call AddInterceptors(...) before AddDataAuditing(sp) in the AddDbContext callback. "
        + "OnConfiguring runs after that callback, so move SaveChanges interceptors added there into "
        + "it. Command, connection and transaction interceptors are unaffected.";

    private static string ContextName(Type? contextType) => contextType?.Name ?? "this DbContext";
}
