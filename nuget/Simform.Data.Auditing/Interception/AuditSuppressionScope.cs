namespace Simform.Data.Auditing;

/// <summary>
/// Suppresses auditing for the current asynchronous flow.
/// </summary>
/// <remarks>
/// <para>
/// The default sink writes audit rows through the same <see cref="Microsoft.EntityFrameworkCore.DbContext"/>
/// that is being audited, so that they enlist in the same transaction without needing a second
/// connection. That nested save would otherwise pass straight back through the interceptor.
/// </para>
/// <para>
/// This is the second line of defence. The first is structural: audit record types are excluded
/// from auditing when their plan is built, so even an unguarded save produces nothing.
/// </para>
/// </remarks>
public sealed class AuditSuppressionScope : IDisposable
{
    private static readonly AsyncLocal<bool> SuppressedFlag = new();
    private readonly bool _previous;
    private bool _disposed;

    private AuditSuppressionScope()
    {
        _previous = SuppressedFlag.Value;
        SuppressedFlag.Value = true;
    }

    /// <summary>Whether auditing is currently suppressed on this asynchronous flow.</summary>
    public static bool IsSuppressed => SuppressedFlag.Value;

    /// <summary>
    /// Suppresses auditing until the returned scope is disposed.
    /// </summary>
    /// <remarks>
    /// Useful for data migrations and seeding, where the changes are not user actions and an audit
    /// record per seeded row is noise.
    /// </remarks>
    public static AuditSuppressionScope Enter() => new();

    /// <summary>Restores the previous suppression state.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SuppressedFlag.Value = _previous;
    }
}
