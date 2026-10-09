namespace Simform.Data.Auditing;

/// <summary>
/// Supplies the correlation identifier shared by every audit record in one logical operation.
/// </summary>
public interface ICorrelationIdProvider
{
    /// <summary>
    /// Returns the current correlation identifier. Called once per <c>SaveChanges</c>.
    /// </summary>
    /// <remarks>
    /// Implementations must always return a value; generate one if nothing is ambient. Like
    /// <see cref="ICurrentUserProvider"/>, this must be cheap and must not perform I/O.
    /// </remarks>
    string GetCorrelationId();
}
