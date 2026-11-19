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
/// portable while still running for real wherever a server is present. The GitHub Actions CI
/// workflow starts a SQL Server container and points this at it, so in CI the tier always runs.
/// </remarks>
internal static class SqlServerAvailability
{
    /// <summary>
    /// What <c>SIMFORM_AUDITING_TEST_SQLSERVER</c> holds: either a server instance, used with Windows
    /// authentication (<c>.\SQLEXPRESS</c>, <c>(localdb)\MSSQLLocalDB</c>, the default), or a full
    /// connection string without a database name, for SQL authentication — which is what CI uses
    /// against its SQL Server container, with a password generated for that run only.
    /// </summary>
    private static readonly string Configured =
        Environment.GetEnvironmentVariable("SIMFORM_AUDITING_TEST_SQLSERVER")
        ?? @"(localdb)\MSSQLLocalDB";

    /// <summary>The server these tests target, for messages. Never includes credentials.</summary>
    public static string ServerInstance => Build("master").DataSource;

    /// <summary>The dedicated database these tests own. Never shared with the demo applications.</summary>
    public const string DatabaseName = "SimformAuditingIntegrationTests";

    /// <summary>A connection string to the <c>master</c> database, for create/drop.</summary>
    public static string MasterConnectionString => Build("master").ConnectionString;

    /// <summary>A connection string to the dedicated test database.</summary>
    public static string ConnectionString
    {
        get
        {
            var builder = Build(DatabaseName);
            builder.MultipleActiveResultSets = true;
            return builder.ConnectionString;
        }
    }

    private static SqlConnectionStringBuilder Build(string database)
    {
        var builder = Configured.Contains('=', StringComparison.Ordinal)
            ? new SqlConnectionStringBuilder(Configured)
            : new SqlConnectionStringBuilder { DataSource = Configured, IntegratedSecurity = true };

        builder.InitialCatalog = database;
        builder.TrustServerCertificate = true;
        return builder;
    }

    private static readonly Lazy<string?> UnavailableReasonLazy = new(ComputeUnavailableReason);

    /// <summary><see langword="null"/> when the server is reachable; otherwise, why it is not.</summary>
    public static string? UnavailableReason => UnavailableReasonLazy.Value;

    public static bool IsAvailable => UnavailableReason is null;

    private static string? ComputeUnavailableReason()
    {
        try
        {
            var builder = Build("master");
            builder.ConnectTimeout = 3;
            using var connection = new SqlConnection(builder.ConnectionString);
            connection.Open();
            return null;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or TimeoutException)
        {
            return $"SQL Server not reachable at '{ServerInstance}': {ex.Message}";
        }
    }
}
