using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// DI registration: the default providers, overriding them, and what
/// <c>AddSimformAuditingForAspNetCore</c> wires up.
/// </summary>
public sealed class RegistrationTests
{
    [Fact]
    public void AddSimformAuditing_registers_a_null_user_provider_by_default()
    {
        var services = new ServiceCollection();
        services.AddSimformAuditing();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<NullCurrentUserProvider>();
        provider.GetRequiredService<ICorrelationIdProvider>().ShouldBeOfType<ActivityCorrelationIdProvider>();
    }

    [Fact]
    public void WithCurrentUser_replaces_the_default_provider()
    {
        var services = new ServiceCollection();
        services.AddSimformAuditing().WithCurrentUser<AmbientCurrentUserProvider>();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<AmbientCurrentUserProvider>();
    }

    [Fact]
    public void WithCorrelationId_replaces_the_default_provider()
    {
        var services = new ServiceCollection();
        services.AddSimformAuditing().WithCorrelationId<FixedCorrelationIdProvider>();

        using var provider = services.BuildServiceProvider();

        var resolved = provider.GetRequiredService<ICorrelationIdProvider>();
        resolved.ShouldBeOfType<FixedCorrelationIdProvider>();
        resolved.GetCorrelationId().ShouldBe("fixed");
    }

    [Fact]
    public void AddSimformAuditingForAspNetCore_wires_the_http_backed_providers()
    {
        var services = new ServiceCollection();
        services.AddSimformAuditingForAspNetCore();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ICurrentUserProvider>().ShouldBeOfType<HttpContextCurrentUserProvider>();
        provider.GetRequiredService<ICorrelationIdProvider>().ShouldBeOfType<HttpContextCorrelationIdProvider>();
    }

    [Fact]
    public void AddSimformAuditingForAspNetCore_still_allows_overriding_the_user_provider()
    {
        // A team that wants ASP.NET Core's correlation handling but a custom user source — reading
        // an API key header instead of claims, say — must be able to keep one default and replace
        // only the other.
        var services = new ServiceCollection();
        services
            .AddSimformAuditingForAspNetCore()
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

        // AddSimformAuditing(IConfiguration) binds the section it is given directly — the caller
        // selects the section, typically "Auditing", the same way any options-binding call does.
        services
            .AddSimformAuditing(config.GetSection(AuditOptions.SectionName))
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
