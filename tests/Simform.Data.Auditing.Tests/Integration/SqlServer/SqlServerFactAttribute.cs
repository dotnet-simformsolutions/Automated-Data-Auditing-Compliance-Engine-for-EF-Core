namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// A <see cref="FactAttribute"/> that skips itself, with a clear reason, when no SQL Server instance
/// is reachable — see <see cref="SqlServerAvailability"/>.
/// </summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!SqlServerAvailability.IsAvailable)
        {
            Skip = SqlServerAvailability.UnavailableReason;
        }
    }
}
