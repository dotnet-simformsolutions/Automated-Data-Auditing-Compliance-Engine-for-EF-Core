using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// DbContext pooling and factories build the options once, so one audit interceptor serves every
/// scope. That is safe only with scope-independent providers, and is refused — before any save, in
/// every environment — otherwise.
/// </summary>
public sealed class SharedOptionsTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public Task InitializeAsync() => _connection.OpenAsync();

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData(false)] // ASP.NET Core in Production
    [InlineData(true)]  // ASP.NET Core in Development
    public async Task A_pooled_context_with_the_ambient_provider_attributes_every_scope_correctly(bool validateScopes)
    {
        var services = Services();
        services.AddDataAuditing().WithCurrentUser<AmbientCurrentUserProvider>();
        services.AddDbContextPool<TestDbContext>((sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes });

        await SaveAsEachAsync(provider, "alice", "bob", "carol");

        (await UserIdsAsync(provider)).ShouldBe(["alice", "bob", "carol"]);
    }

    [Fact]
    public async Task A_singleton_context_factory_with_the_ambient_provider_attributes_every_scope_correctly()
    {
        var services = Services();
        services.AddDataAuditing().WithCurrentUser<AmbientCurrentUserProvider>();
        services.AddDbContextFactory<TestDbContext>((sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var factory = provider.GetRequiredService<IDbContextFactory<TestDbContext>>();
        await using (var setup = await factory.CreateDbContextAsync())
        {
            await setup.Database.EnsureCreatedAsync();
        }

        foreach (var who in new[] { "alice", "bob" })
        {
            using (AuditContext.BeginScope(new AuditUser(who, who, null)))
            {
                await using var db = await factory.CreateDbContextAsync();
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = who });
                await db.SaveChangesAsync();
            }
        }

        await using var read = await factory.CreateDbContextAsync();
        (await read.Set<AuditEntry>().OrderBy(a => a.Id).Select(a => a.UserId).ToListAsync()).ShouldBe(["alice", "bob"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pooled_context_with_a_scope_bound_provider_is_refused_before_any_save(bool validateScopes)
    {
        var services = Services();
        services.AddScoped<RequestUser>();
        services.AddDataAuditing().WithCurrentUser<RequestUserProvider>();
        services.AddDbContextPool<TestDbContext>((sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes });

        using var scope = provider.CreateScope();
        var error = Should.Throw<AuditingConfigurationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());

        error.Message.ShouldContain(typeof(RequestUserProvider).FullName!);
        error.Message.ShouldContain("[AuditScopeIndependent]");
    }

    [Fact]
    public void A_context_resolved_from_the_root_provider_with_a_scope_bound_provider_is_refused()
    {
        var services = Services();
        services.AddScoped<RequestUser>();
        services.AddDataAuditing().WithCurrentUser<RequestUserProvider>();
        services.AddDbContext<TestDbContext>((sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });

        Should.Throw<AuditingConfigurationException>(() => provider.GetRequiredService<TestDbContext>());
    }

    [Fact]
    public async Task A_scope_bound_provider_marked_scope_independent_is_trusted()
    {
        var services = Services();
        services.AddDataAuditing().WithCurrentUser<DeclaredAmbientUserProvider>();
        services.AddDbContextPool<TestDbContext>((sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await SaveAsEachAsync(provider, "dave");

        (await UserIdsAsync(provider)).ShouldBe(["dave"]);
    }

    [Fact]
    public async Task A_scoped_context_factory_keeps_per_scope_providers_working()
    {
        var services = Services();
        services.AddScoped<RequestUser>();
        services.AddDataAuditing().WithCurrentUser<RequestUserProvider>();
        services.AddDbContextFactory<TestDbContext>(
            (sp, o) => o.UseSqlite(_connection).AddDataAuditing(sp),
            ServiceLifetime.Scoped);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        foreach (var who in new[] { "erin", "frank" })
        {
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<RequestUser>().Id = who;
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = who });
            await db.SaveChangesAsync();
        }

        await using var read = provider.CreateAsyncScope();
        var readDb = await read.ServiceProvider.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        await using (readDb)
        {
            (await readDb.Set<AuditEntry>().OrderBy(a => a.Id).Select(a => a.UserId).ToListAsync()).ShouldBe(["erin", "frank"]);
        }
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        return services;
    }

    private static async Task SaveAsEachAsync(IServiceProvider provider, params string[] users)
    {
        using (var setup = provider.CreateScope())
        {
            await setup.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        }

        foreach (var who in users)
        {
            using (AuditContext.BeginScope(new AuditUser(who, who, null)))
            {
                using var scope = provider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = who });
                await db.SaveChangesAsync();
            }
        }
    }

    private static async Task<List<string?>> UserIdsAsync(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TestDbContext>()
            .Set<AuditEntry>().OrderBy(a => a.Id).Select(a => a.UserId).ToListAsync();
    }

    /// <summary>A per-request holder filled in by middleware or a message handler.</summary>
    private sealed class RequestUser
    {
        public string? Id { get; set; }
    }

    /// <summary>Captures the scope's holder: correct per scope, wrong when shared.</summary>
    private sealed class RequestUserProvider(RequestUser user) : ICurrentUserProvider
    {
        public AuditUser? GetCurrentUser() => user.Id is null ? null : new AuditUser(user.Id, user.Id, null);
    }

    /// <summary>Reads ambient state at call time, and says so.</summary>
    [AuditScopeIndependent]
    private sealed class DeclaredAmbientUserProvider : ICurrentUserProvider
    {
        public AuditUser? GetCurrentUser() => AuditContext.CurrentUser;
    }
}
