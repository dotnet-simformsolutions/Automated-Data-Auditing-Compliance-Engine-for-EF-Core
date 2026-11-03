using Simform.Data.Auditing;

namespace Simform.Data.Auditing.ExternalDemo.Api.Providers;

/// <summary>
/// A development/test-only <see cref="ICurrentUserProvider"/> that reads the acting user from a
/// request header, so this demo can simulate different users without standing up real
/// authentication.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not for production.</b> A header the caller sets is not an authentication mechanism — anyone
/// can claim to be anyone. This exists purely so the demo's audit trail can show more than one
/// attributed user without the ceremony of a real identity provider, and <c>Program.cs</c> registers
/// it only in the Development environment. A production application would
/// register <c>HttpContextCurrentUserProvider</c> from <c>Simform.Data.Auditing.AspNetCore</c>
/// instead (see the package README), reading the user from an authenticated
/// <c>ClaimsPrincipal</c>.
/// </para>
/// <para>
/// This class lives in the demo application, not in the audited package, because it is exactly the
/// kind of host-specific concern the package's architecture asks the consuming application to
/// supply: <c>ICurrentUserProvider</c> is an extension point, not something the package can
/// implement generically for every possible host.
/// </para>
/// </remarks>
/// <param name="httpContextAccessor">Provides access to the current request.</param>
public sealed class DevelopmentCurrentUserProvider(IHttpContextAccessor httpContextAccessor) : ICurrentUserProvider
{
    /// <summary>The header the demo reads the simulated user id from.</summary>
    public const string UserHeaderName = "X-Dev-User";

    /// <summary>The header the demo reads an optional simulated tenant id from.</summary>
    public const string TenantHeaderName = "X-Dev-Tenant";

    /// <inheritdoc />
    /// <remarks>
    /// Returns <see langword="null"/> when the header is absent, exactly like an unauthenticated
    /// request would in a real deployment — see <c>docs/IDENTITY.md</c> in the package repository
    /// for why that is the correct behaviour rather than inventing a placeholder user.
    /// </remarks>
    public AuditUser? GetCurrentUser()
    {
        var context = httpContextAccessor.HttpContext;
        var userId = context?.Request.Headers[UserHeaderName].ToString();

        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var tenantId = context?.Request.Headers[TenantHeaderName].ToString();

        return new AuditUser(
            userId,
            UserName: userId,
            TenantId: string.IsNullOrWhiteSpace(tenantId) ? null : tenantId);
    }
}
