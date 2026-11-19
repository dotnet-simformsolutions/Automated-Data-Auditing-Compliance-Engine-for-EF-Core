using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Simform.Data.Auditing.Tests.Fixtures;

/// <summary>
/// A disposable host wiring the auditing pipeline over a SQLite in-memory database.
/// </summary>
/// <remarks>
/// SQLite rather than SQL Server on purpose: if provider-specific coupling ever creeps into the core
/// package, these tests stop compiling or stop passing. It is the enforcement mechanism behind the
/// provider-independence claim, not just a convenience.
/// </remarks>
internal sealed class AuditingTestHost : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;

    private AuditingTestHost(SqliteConnection connection, ServiceProvider services)
    {
        _connection = connection;
        _services = services;
    }

    public IServiceProvider Services => _services;

    public static async Task<AuditingTestHost> CreateAsync(
        Action<AuditOptions>? configureAuditing = null,
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureDbContext = null)
    {
        // The connection must stay open: closing it drops an in-memory SQLite database.
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));

        services.AddDataAuditing(options =>
        {
            options.SourceName = "tests";
            configureAuditing?.Invoke(options);
        });

        services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(
            new AuditUser("user-1", "Test User", "tenant-a")));

        services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider("corr-1"));

        configureServices?.Invoke(services);

        services.AddDbContext<TestDbContext>((sp, options) =>
        {
            options
                .UseSqlite(connection)
                .AddDataAuditing(sp);

            // Added after auditing, so test interceptors run after the auditing interceptor.
            configureDbContext?.Invoke(options);
        });

        var provider = services.BuildServiceProvider();

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        return new AuditingTestHost(connection, provider);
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

    /// <summary>Returns every audit record written so far, oldest first.</summary>
    public Task<List<AuditEntry>> GetAuditEntriesAsync() =>
        InScopeAsync(db => db.Set<AuditEntry>()
            .AsNoTracking()
            .OrderBy(a => a.Id)
            .ToListAsync());

    /// <summary>Returns the single audit record for an entity type, failing if there is not exactly one.</summary>
    public async Task<AuditEntry> GetSingleRecordAsync(string entityTypeSuffix)
    {
        var records = await GetAuditEntriesAsync();
        return records.Single(r => r.EntityType.EndsWith(entityTypeSuffix, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

/// <summary>A correlation provider returning a fixed value, so assertions are deterministic.</summary>
internal sealed class FixedCorrelationIdProvider(string value) : ICorrelationIdProvider
{
    public string GetCorrelationId() => value;
}

/// <summary>Reads a JSON snapshot in tests.</summary>
internal static class SnapshotJson
{
    public static JsonElement Parse(string? json) =>
        JsonDocument.Parse(json ?? throw new InvalidOperationException("Snapshot was null.")).RootElement;

    public static string? StringOrNull(string? json, string property)
    {
        var root = Parse(json);
        return root.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;
    }

    public static bool Has(string? json, string property) =>
        Parse(json).TryGetProperty(property, out _);
}
