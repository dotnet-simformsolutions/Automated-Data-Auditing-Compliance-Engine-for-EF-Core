using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Simform.Data.Auditing.Tests.Fixtures;

/// <summary>
/// A SQLite in-memory host for an arbitrary <see cref="DbContext"/>, for tests whose model does not
/// belong in the shared <see cref="TestDbContext"/> (framework entity types, odd value types).
/// Captures log events so tests can assert on what the pipeline reported.
/// </summary>
internal sealed class ContextHost<TContext> : IAsyncDisposable
    where TContext : DbContext
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;

    private ContextHost(SqliteConnection connection, ServiceProvider services, CapturingLoggerProvider logs)
    {
        _connection = connection;
        _services = services;
        Logs = logs;
    }

    public CapturingLoggerProvider Logs { get; }

    public static async Task<ContextHost<TContext>> CreateAsync(
        Action<AuditOptions>? configureAuditing = null,
        Action<IAuditingBuilder>? configureBuilder = null)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));

        var builder = services.AddDataAuditing(options =>
        {
            options.SourceName = "tests";
            configureAuditing?.Invoke(options);
        });
        configureBuilder?.Invoke(builder);

        services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(new AuditUser("user-1", "Test User")));
        services.AddDbContext<TContext>((sp, options) => options.UseSqlite(connection).AddDataAuditing(sp));

        var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<TContext>().Database.EnsureCreatedAsync();
        }

        return new ContextHost<TContext>(connection, provider, logs);
    }

    public async Task<T> InScopeAsync<T>(Func<TContext, Task<T>> work)
    {
        using var scope = _services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    public async Task<List<AuditEntry>> GetAuditEntriesAsync()
    {
        // SQLite cannot ORDER BY a DateTimeOffset; GUID v7 ids are time-ordered, so sort on the client.
        var records = await InScopeAsync(db => db.Set<AuditEntry>().AsNoTracking().ToListAsync());
        return [.. records.OrderBy(e => e.TimestampUtc).ThenBy(e => e.Id)];
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> Events { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Events.Enqueue((logLevel, eventId, formatter(state, exception)));
    }
}
