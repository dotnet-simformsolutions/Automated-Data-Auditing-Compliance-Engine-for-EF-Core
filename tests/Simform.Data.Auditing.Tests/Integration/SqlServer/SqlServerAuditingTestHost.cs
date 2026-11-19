using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration.SqlServer;

/// <summary>
/// Wires the auditing pipeline over the shared SQL Server integration-test database.
/// </summary>
/// <remarks>
/// Deliberately mirrors <see cref="AuditingTestHost"/> (same <see cref="TestDbContext"/> model, same
/// DI wiring pattern) so the two tiers are easy to compare and nothing about the interceptor's
/// configuration differs between "on SQLite" and "on SQL Server" — only the provider does.
/// </remarks>
internal sealed class SqlServerAuditingTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private SqlServerAuditingTestHost(ServiceProvider services, string correlationId)
    {
        _services = services;
        CorrelationId = correlationId;
    }

    public IServiceProvider Services => _services;

    /// <summary>
    /// A correlation id unique to this host instance, so a test can filter to only the rows it
    /// produced on a database shared across the whole collection.
    /// </summary>
    public string CorrelationId { get; }

    public static Task<SqlServerAuditingTestHost> CreateAsync(
        Action<AuditOptions>? configureAuditing = null,
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureDbContext = null)
    {
        // Unique per host, not a fixed literal like the SQLite tier's "corr-1" — this database is
        // shared across every test in the collection, so a fixed correlation id would let tests
        // observe each other's rows.
        var correlationId = $"corr-{Guid.CreateVersion7():N}";

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));

        services.AddDataAuditing(options =>
        {
            options.SourceName = "sqlserver-integration-tests";
            configureAuditing?.Invoke(options);
        });

        services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(
            new AuditUser("user-1", "Test User", "tenant-a")));

        services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider(correlationId));

        configureServices?.Invoke(services);

        services.AddDbContext<TestDbContext>((sp, options) =>
        {
            options
                .UseSqlServer(SqlServerAvailability.ConnectionString)
                .AddDataAuditing(sp);

            configureDbContext?.Invoke(options);
        });

        return Task.FromResult(new SqlServerAuditingTestHost(services.BuildServiceProvider(), correlationId));
    }

    /// <summary>Runs work in a fresh scope, mirroring one request.</summary>
    public async Task<T> InScopeAsync<T>(Func<TestDbContext, Task<T>> work)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        return await work(db);
    }

    /// <summary>Runs work in a fresh scope, mirroring one request.</summary>
    public async Task InScopeAsync(Func<TestDbContext, Task> work)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await work(db);
    }

    /// <summary>Runs work in a fresh scope with access to the scope's services.</summary>
    public async Task<T> InScopeAsync<T>(Func<TestDbContext, IServiceProvider, Task<T>> work)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        return await work(db, scope.ServiceProvider);
    }

    public async Task InScopeAsync(Func<TestDbContext, IServiceProvider, Task> work)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await work(db, scope.ServiceProvider);
    }

    /// <summary>
    /// This host's own audit entries, oldest first — filtered to <see cref="CorrelationId"/> rather
    /// than "every row in the table", since the database is shared across every test in the
    /// collection.
    /// </summary>
    public Task<List<AuditEntry>> GetEntriesAsync() =>
        InScopeAsync(db => db.Set<AuditEntry>()
            .AsNoTracking()
            .Where(a => a.CorrelationId == CorrelationId)
            .OrderBy(a => a.Id)
            .ToListAsync());

    /// <summary>The single entry of this host's own run matching an entity type suffix.</summary>
    public async Task<AuditEntry> GetSingleEntryAsync(string entityTypeSuffix)
    {
        var entries = await GetEntriesAsync();
        return entries.Single(r => r.EntityType.EndsWith(entityTypeSuffix, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();
}
