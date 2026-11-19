using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// Runs the shipped <c>docs/sql/audit-immutability.sql</c> against real SQL Server and then tries,
/// as the application's runtime principal, every way of removing or rewriting audit rows.
/// </summary>
/// <remarks>
/// The principals are database users without a login, impersonated with <c>EXECUTE AS USER</c>,
/// which is exactly how SQL Server evaluates the permissions of an application connecting as them.
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
public sealed partial class SqlServerImmutabilityScriptTests
{
    [SqlServerFact]
    public async Task The_runtime_principal_can_insert_and_read_but_never_change_or_remove_audit_rows()
    {
        await using var connection = await OpenAsync();
        var principal = await CreateUserAsync(connection, "db_datareader", "db_datawriter");
        try
        {
            await RunShippedScriptAsync(connection, principal);

            await ExecuteAsync(connection, $"EXECUTE AS USER = N'{principal}';");
            try
            {
                var id = Guid.CreateVersion7();
                await ExecuteAsync(
                    connection,
                    "INSERT INTO dbo.AuditEntry (Id, TimestampUtc, EntityType, EntityId, Action, SchemaVersion) "
                    + $"VALUES ('{id}', SYSUTCDATETIME(), N'Script.Probe', N'1', 1, 1);");

                (await ScalarAsync<int>(connection, $"SELECT COUNT(*) FROM dbo.AuditEntry WHERE Id = '{id}';")).ShouldBe(1);

                var attempts = new Dictionary<string, string>
                {
                    ["UPDATE"] = $"UPDATE dbo.AuditEntry SET UserId = N'tampered' WHERE Id = '{id}';",
                    ["DELETE"] = $"DELETE FROM dbo.AuditEntry WHERE Id = '{id}';",
                    ["TRUNCATE"] = "TRUNCATE TABLE dbo.AuditEntry;",
                    ["DROP TABLE"] = "DROP TABLE dbo.AuditEntry;",
                    ["ALTER TABLE"] = "ALTER TABLE dbo.AuditEntry ADD Tampered int NULL;",
                    ["CREATE USER"] = "CREATE USER shadow_probe WITHOUT LOGIN;",
                };

                // Granting itself DELETE is refused with an informational message rather than an
                // error, so it is attempted first and the DELETE below proves it had no effect.
                try
                {
                    await ExecuteAsync(connection, $"GRANT DELETE ON dbo.AuditEntry TO [{principal}];");
                }
                catch (SqlException)
                {
                    // Refused outright is fine too.
                }

                foreach (var (name, sql) in attempts)
                {
                    var error = await Should.ThrowAsync<SqlException>(() => ExecuteAsync(connection, sql), name);
                    error.Number.ShouldBeOneOf([229, 1088, 3701, 4902, 15247, 15151, 262], $"{name}: {error.Message}");
                }

                (await ScalarAsync<int>(connection, $"SELECT COUNT(*) FROM dbo.AuditEntry WHERE Id = '{id}';")).ShouldBe(1);
            }
            finally
            {
                await ExecuteAsync(connection, "REVERT;");
            }
        }
        finally
        {
            await DropUserAsync(connection, principal);
        }
    }

    [SqlServerFact]
    public async Task The_script_refuses_a_db_owner_runtime_principal()
    {
        await using var connection = await OpenAsync();
        var principal = await CreateUserAsync(connection, "db_owner");
        try
        {
            var error = await Should.ThrowAsync<SqlException>(() => RunShippedScriptAsync(connection, principal));
            error.Number.ShouldBe(50001);
        }
        finally
        {
            await DropUserAsync(connection, principal);
        }
    }

    [SqlServerFact]
    public async Task The_script_refuses_a_principal_that_can_create_and_impersonate_users()
    {
        await using var connection = await OpenAsync();
        var principal = await CreateUserAsync(connection, "db_datareader", "db_datawriter");
        try
        {
            await ExecuteAsync(connection, $"GRANT ALTER ANY USER TO [{principal}];");

            var error = await Should.ThrowAsync<SqlException>(() => RunShippedScriptAsync(connection, principal));
            error.Number.ShouldBe(50002);
            error.Message.ShouldContain("ALTER ANY USER");
        }
        finally
        {
            await DropUserAsync(connection, principal);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static async Task RunShippedScriptAsync(SqlConnection connection, string principal)
    {
        var script = (await File.ReadAllTextAsync(ScriptPath())).Replace("$(AppPrincipal)", principal, StringComparison.Ordinal)
            .Replace("$(AuditTable)", "dbo.AuditEntry", StringComparison.Ordinal); // no ToTable in TestDbContext

        foreach (var batch in BatchSeparator().Split(script))
        {
            if (!string.IsNullOrWhiteSpace(batch))
            {
                await ExecuteAsync(connection, batch);
            }
        }
    }

    private static string ScriptPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "sql", "audit-immutability.sql");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("docs/sql/audit-immutability.sql was not found above the test output directory.");
    }

    private static async Task<SqlConnection> OpenAsync()
    {
        // Unpooled: EXECUTE AS context must never leak to another test through the pool.
        var builder = new SqlConnectionStringBuilder(SqlServerAvailability.ConnectionString) { Pooling = false };
        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<string> CreateUserAsync(SqlConnection connection, params string[] roles)
    {
        var name = $"audit_rt_{Guid.NewGuid():N}"[..24];
        await ExecuteAsync(connection, $"CREATE USER [{name}] WITHOUT LOGIN;");
        foreach (var role in roles)
        {
            await ExecuteAsync(connection, $"ALTER ROLE [{role}] ADD MEMBER [{name}];");
        }

        return name;
    }

    private static async Task DropUserAsync(SqlConnection connection, string name)
    {
        await ExecuteAsync(
            connection,
            $"IF IS_ROLEMEMBER(N'audit_writer', N'{name}') = 1 ALTER ROLE audit_writer DROP MEMBER [{name}]; DROP USER [{name}];");
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();
}
