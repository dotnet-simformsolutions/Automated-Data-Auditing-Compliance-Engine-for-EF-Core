namespace Simform.Data.Auditing;

/// <summary>
/// Declares that an <see cref="ICurrentUserProvider"/>, <see cref="ICorrelationIdProvider"/>,
/// <see cref="IAuditMetadataEnricher"/>, <see cref="IAuditSink"/> or <see cref="IAuditFailureHandler"/>
/// is safe to share between scopes and threads: it reads its answer from ambient state at call time
/// (for example <c>IHttpContextAccessor</c>, an <c>AsyncLocal</c>, or <c>Activity.Current</c>) or
/// from the arguments it is given, never from per-scope services captured in its constructor.
/// </summary>
/// <remarks>
/// <para>Only such providers can be used with a DbContext whose options are built once and shared
/// across scopes — <c>AddDbContextPool</c>, <c>AddPooledDbContextFactory</c>, a singleton
/// <c>AddDbContextFactory</c>, or a context resolved from the root provider. There, one audit
/// interceptor serves every request, so a provider that remembered "its" scope's user would
/// attribute every change to that one user. Auditing refuses that configuration unless every
/// provider carries this attribute.</para>
/// <para>All of the package's own providers are scope-independent. Apply the attribute to your own
/// only when it is genuinely true: it disables the safety check.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class AuditScopeIndependentAttribute : Attribute
{
}
