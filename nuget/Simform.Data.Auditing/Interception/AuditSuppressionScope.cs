namespace Simform.Data.Auditing;

/// <summary>
/// Suppresses auditing for the current asynchronous flow.
/// </summary>
/// <remarks>
/// <para>
/// Saves made inside the scope, and audited bulk operations, produce no audit records. Use it for
/// maintenance work that is deliberately unaudited, such as a data migration or a custom
/// <see cref="IAuditSink"/> that saves through the audited context.
/// </para>
/// <para>
/// The default sink does not need it: it writes the audit rows without going through
/// <c>SaveChanges</c>, and audit record types are excluded from auditing when their plan is built
/// anyway.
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
