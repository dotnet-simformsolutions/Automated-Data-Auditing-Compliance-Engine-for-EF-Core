using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Serialization;

/// <summary>
/// Invalid options fail when the application starts, not on the first audited save, where under
/// fail-closed they would block every write.
/// </summary>
public sealed class OptionsValidationTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(AuditOptions.MinimumMaxValueLength - 1)]
    public async Task A_host_with_an_unusable_MaxValueLength_refuses_to_start(int maxValueLength)
    {
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddDataAuditing(o => o.MaxValueLength = maxValueLength);

        using var host = builder.Build();

        var ex = await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
        ex.Message.ShouldContain(nameof(AuditOptions.MaxValueLength));
    }

    [Fact]
    public void Without_a_host_the_options_fail_when_first_resolved()
    {
        var services = new ServiceCollection();
        services.AddDataAuditing(o => o.MaxValueLength = 0);

        using var provider = services.BuildServiceProvider();

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AuditOptions>>().Value);
    }

    [Fact]
    public void Null_mask_text_and_undefined_enum_values_are_rejected()
    {
        var services = new ServiceCollection();
        services.AddDataAuditing(o =>
        {
            o.MaskText = null!;
            o.FailureMode = (AuditFailureMode)42;
        });

        using var provider = services.BuildServiceProvider();

        var ex = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AuditOptions>>().Value);
        ex.Failures.Count().ShouldBe(2);
    }

    [Fact]
    public void Default_options_are_valid()
    {
        var services = new ServiceCollection();
        services.AddDataAuditingForAspNetCore();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<AuditOptions>>().Value.MaxValueLength.ShouldBe(8 * 1024);
        provider.GetRequiredService<IOptions<AspNetCoreAuditOptions>>().Value.MaxCorrelationIdLength.ShouldBe(128);
    }

    [Theory]
    [InlineData("X-Correlation-ID", 0)]
    [InlineData(" ", 128)]
    public void Unusable_correlation_settings_are_rejected(string header, int maxLength)
    {
        var services = new ServiceCollection();
        services.AddDataAuditingForAspNetCore(configureAspNetCore: o =>
        {
            o.CorrelationHeader = header;
            o.MaxCorrelationIdLength = maxLength;
        });

        using var provider = services.BuildServiceProvider();

        Should.Throw<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AspNetCoreAuditOptions>>().Value);
    }
}
