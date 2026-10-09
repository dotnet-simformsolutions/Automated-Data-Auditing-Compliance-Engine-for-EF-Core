namespace Simform.Data.Auditing;

/// <summary>
/// Receives audit records that could not be persisted, when running in
/// <see cref="AuditFailureMode.FailOpen"/>.
/// </summary>
/// <remarks>
/// <see cref="AuditFailureMode.FailOpen"/> requires a registered handler. Choosing to keep serving
/// requests when the audit store is unavailable is a legitimate trade-off; choosing to lose the
/// records silently is not, so the package will not start without somewhere for them to go.
/// </remarks>
public interface IAuditFailureHandler
{
    /// <summary>Handles records that could not be written.</summary>
    /// <param name="records">The records that were lost.</param>
    /// <param name="failure">The failure that prevented the write.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    ValueTask OnAuditFailedAsync(
        IReadOnlyList<AuditEntry> records,
        Exception failure,
        CancellationToken cancellationToken);
}
