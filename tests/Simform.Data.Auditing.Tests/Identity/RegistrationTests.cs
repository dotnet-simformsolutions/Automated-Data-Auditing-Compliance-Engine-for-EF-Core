using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// DI registration: the default providers, overriding them, and what
/// <c>AddDataAuditingForAspNetCore</c> wires up.
/// </summary>
public sealed class RegistrationTests
{
    [Fact]
    public void AddDataAuditing_registers_a_null_user_provider_by_default()
    {
        var services = new ServiceCollection();
        services.AddDataAuditing();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<NullCurrentUserProvider>();
        provider.GetRequiredService<ICorrelationIdProvider>().ShouldBeOfType<ActivityCorrelationIdProvider>();
    }

    [Fact]
    public void The_pre_3_0_registration_names_still_work_as_obsolete_aliases()
    {
        // Upgrading from 2.x must produce a warning pointing at the new name, not a broken build.
#pragma warning disable CS0618
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSimformAuditingForAspNetCore();
        services.AddSimformAuditing();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder();
        options.AddSimformAuditing(scope.ServiceProvider);
#pragma warning restore CS0618

        scope.ServiceProvider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<HttpContextCurrentUserProvider>();
        options.Options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()!
            .Interceptors!.Count().ShouldBe(2);
    }

    [Fact]
    public void WithCurrentUser_replaces_the_default_provider()
    {
        var services = new ServiceCollection();
        services.AddDataAuditing().WithCurrentUser<AmbientCurrentUserProvider>();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<AmbientCurrentUserProvider>();
    }

    [Fact]
    public void WithCorrelationId_replaces_the_default_provider()
    {
        var services = new ServiceCollection();
        services.AddDataAuditing().WithCorrelationId<FixedCorrelationIdProvider>();

        using var provider = services.BuildServiceProvider();

        var resolved = provider.GetRequiredService<ICorrelationIdProvider>();
        resolved.ShouldBeOfType<FixedCorrelationIdProvider>();
        resolved.GetCorrelationId().ShouldBe("fixed");
    }

    [Fact]
    public void AddDataAuditingForAspNetCore_wires_the_http_backed_providers()
    {
        var services = new ServiceCollection();
        services.AddDataAuditingForAspNetCore();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<HttpContextCurrentUserProvider>();
        provider.GetRequiredService<ICorrelationIdProvider>().ShouldBeOfType<HttpContextCorrelationIdProvider>();
    }

    [Fact]
    public void AddDataAuditingForAspNetCore_still_allows_overriding_the_user_provider()
    {
        // A team that wants ASP.NET Core's correlation handling but a custom user source — reading
        // an API key header instead of claims, say — must be able to keep one default and replace
        // only the other.
        var services = new ServiceCollection();
        services
            .AddDataAuditingForAspNetCore()
            .WithCurrentUser<AmbientCurrentUserProvider>();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<AmbientCurrentUserProvider>();
        provider.GetRequiredService<ICorrelationIdProvider>().ShouldBeOfType<HttpContextCorrelationIdProvider>();
    }

    [Fact]
    public void AuditingOptions_bind_from_configuration()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auditing:SourceName"] = "configured-source",
                ["Auditing:FailureMode"] = "FailOpen",
            })
            .Build();

        // AddDataAuditing(IConfiguration) binds the section it is given directly — the caller
        // selects the section, typically "Auditing", the same way any options-binding call does.
        services
            .AddDataAuditing(config.GetSection(AuditOptions.SectionName))
            .WithFailureHandler<NoOpFailureHandler>();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AuditOptions>>().Value;

        options.SourceName.ShouldBe("configured-source");
        options.FailureMode.ShouldBe(AuditFailureMode.FailOpen);
    }

    private sealed class FixedCorrelationIdProvider : ICorrelationIdProvider
    {
        public string GetCorrelationId() => "fixed";
    }

    private sealed class NoOpFailureHandler : IAuditFailureHandler
    {
        public ValueTask OnAuditFailedAsync(
            IReadOnlyList<AuditEntry> records, Exception failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
