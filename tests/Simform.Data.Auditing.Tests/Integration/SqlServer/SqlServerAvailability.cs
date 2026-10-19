using Microsoft.Data.SqlClient;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// Whether the SQL Server integration tier has a real server to run against, checked once and
/// cached.
/// </summary>
/// <remarks>
/// This is the "real relational database provider, not mocked EF Core behaviour" tier the test
/// brief asks for. It needs an actual SQL Server instance, which is not guaranteed to be present on
/// every machine this suite runs on — <see cref="SqlServerFactAttribute"/> skips these tests with a
/// clear reason rather than failing the whole run when one is not reachable, so the suite stays
/// portable while still running for real wherever a server is present. The GitHub Actions publish
/// workflow has none, so there only the SQLite tier runs.
/// </remarks>
internal static class SqlServerAvailability
{
    /// <summary>
    /// The server instance these tests target. Defaults to SQL Server LocalDB, which ships with
    /// Visual Studio; set the <c>SIMFORM_AUDITING_TEST_SQLSERVER</c> environment variable to use
    /// another instance (CI, a full SQL Server, SQL Express — e.g. <c>.\SQLEXPRESS</c>).
    /// </summary>
    public static string ServerInstance { get; } =
        Environment.GetEnvironmentVariable("SIMFORM_AUDITING_TEST_SQLSERVER")
        ?? @"(localdb)\MSSQLLocalDB";

    /// <summary>The dedicated database these tests own. Never shared with the demo applications.</summary>
    public const string DatabaseName = "SimformAuditingIntegrationTests";

    /// <summary>A connection string to the <c>master</c> database, for create/drop.</summary>
    public static string MasterConnectionString =>
        $@"Server={ServerInstance};Database=master;Trusted_Connection=True;TrustServerCertificate=True";

    /// <summary>A connection string to the dedicated test database.</summary>
    public static string ConnectionString =>
        $@"Server={ServerInstance};Database={DatabaseName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

    private static readonly Lazy<string?> UnavailableReasonLazy = new(ComputeUnavailableReason);

    /// <summary><see langword="null"/> when the server is reachable; otherwise, why it is not.</summary>
    public static string? UnavailableReason => UnavailableReasonLazy.Value;

    public static bool IsAvailable => UnavailableReason is null;

    private static string? ComputeUnavailableReason()
    {
        try
        {
            using var connection = new SqlConnection(MasterConnectionString + ";Connect Timeout=3");
            connection.Open();
            return null;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or TimeoutException)
        {
            return $"SQL Server not reachable at '{ServerInstance}': {ex.Message}";
        }
    }
}
