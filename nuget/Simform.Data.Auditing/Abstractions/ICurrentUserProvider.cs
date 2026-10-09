namespace Simform.Data.Auditing;

/// <summary>
/// Resolves the user that an audited change should be attributed to.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately synchronous. This runs on the <c>SaveChanges</c> hot path, and an asynchronous
/// signature invites implementations that call a user service or query a database from inside an
/// interceptor — which is both an N+1 and a re-entrancy hazard.
/// </para>
/// <para>
/// Implementations must be cheap and must not perform I/O. A host that needs asynchronous
/// resolution should do it once at the request or message boundary and stash the result.
/// </para>
/// </remarks>
public interface ICurrentUserProvider
{
    /// <summary>
    /// Returns the current user, or <see langword="null"/> when no user can be resolved.
    /// </summary>
    /// <remarks>
    /// Returning <see langword="null"/> is correct for unauthenticated or system contexts. Never
    /// invent a placeholder principal — an audit trail that claims "anonymous" made a change is
    /// worse than one that admits it does not know.
    /// </remarks>
    AuditUser? GetCurrentUser();
}
