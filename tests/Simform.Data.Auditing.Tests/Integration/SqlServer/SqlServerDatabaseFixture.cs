using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// Creates the dedicated integration-test database once for the whole collection, and drops it
/// afterwards.
/// </summary>
/// <remarks>
/// <para>
/// Schema is created with <c>EnsureCreatedAsync</c> rather than by applying migrations. The goal of
/// this tier is proving the interceptor's behaviour against a real relational engine — transaction
/// semantics, real <c>datetimeoffset</c> handling, and so on — not re-verifying the migration path,
/// which is already exercised end to end by <c>samples/</c> and <c>external-demo/</c>.
/// </para>
/// <para>
/// If <see cref="SqlServerAvailability.IsAvailable"/> is <see langword="false"/>, both lifecycle
/// methods are no-ops: every test in the collection is skipped by <see cref="SqlServerFactAttribute"/>
/// before it would ever use this fixture, so there is nothing to set up or tear down.
/// </para>
/// </remarks>
public sealed class SqlServerDatabaseFixture : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        if (!SqlServerAvailability.IsAvailable)
        {
            return;
        }

        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlServer(SqlServerAvailability.ConnectionString)
            .Options;

        await using var db = new TestDbContext(options);
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        if (!SqlServerAvailability.IsAvailable)
        {
            return;
        }

        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlServer(SqlServerAvailability.ConnectionString)
            .Options;

        await using var db = new TestDbContext(options);
        await db.Database.EnsureDeletedAsync();
    }
}

/// <summary>
/// Every SQL Server integration test shares one <see cref="SqlServerDatabaseFixture"/> and runs
/// sequentially against the same real database — set up once, torn down once, no per-test isolation
/// via a fresh database (unlike the SQLite tier, where each test gets its own in-memory instance).
/// Tests in this collection filter by their own correlation id or entity id rather than asserting on
/// whole-table counts, for exactly that reason.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerDatabaseFixture>
{
    public const string Name = "SqlServer integration";
}
