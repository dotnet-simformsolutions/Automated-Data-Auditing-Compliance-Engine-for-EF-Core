using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing;
using Simform.Data.Auditing.AspNetCore;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires the ASP.NET Core user and correlation providers into the auditing pipeline.
/// </summary>
public static class AspNetCoreAuditingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the HTTP-backed providers and returns the auditing builder.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureAuditing">Optional core auditing options.</param>
    /// <param name="configureAspNetCore">Optional header and claim options.</param>
    /// <returns>The auditing builder, for further registration.</returns>
    public static IAuditingBuilder AddDataAuditingForAspNetCore(
        this IServiceCollection services,
        Action<AuditOptions>? configureAuditing = null,
        Action<AspNetCoreAuditOptions>? configureAspNetCore = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var builder = services.AddDataAuditing(configureAuditing);
        return Configure(services, builder, configureAspNetCore);
    }

    /// <summary>
    /// Registers the HTTP-backed providers, binding core options from configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section to bind, typically <c>Auditing</c>.</param>
    /// <param name="configureAspNetCore">Optional header and claim options.</param>
    /// <returns>The auditing builder, for further registration.</returns>
    public static IAuditingBuilder AddDataAuditingForAspNetCore(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AspNetCoreAuditOptions>? configureAspNetCore = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var builder = services.AddDataAuditing(configuration);
        return Configure(services, builder, configureAspNetCore);
    }

    /// <summary>Former name of <see cref="AddDataAuditingForAspNetCore(IServiceCollection, Action{AuditOptions}?, Action{AspNetCoreAuditOptions}?)"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureAuditing">Optional core auditing options.</param>
    /// <param name="configureAspNetCore">Optional header and claim options.</param>
    /// <returns>The auditing builder, for further registration.</returns>
    [Obsolete("Renamed to AddDataAuditingForAspNetCore in 3.0.0. This alias will be removed in a future major version.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IAuditingBuilder AddSimformAuditingForAspNetCore(
        this IServiceCollection services,
        Action<AuditOptions>? configureAuditing = null,
        Action<AspNetCoreAuditOptions>? configureAspNetCore = null) =>
        services.AddDataAuditingForAspNetCore(configureAuditing, configureAspNetCore);

    /// <summary>Former name of <see cref="AddDataAuditingForAspNetCore(IServiceCollection, IConfiguration, Action{AspNetCoreAuditOptions}?)"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section to bind, typically <c>Auditing</c>.</param>
    /// <param name="configureAspNetCore">Optional header and claim options.</param>
    /// <returns>The auditing builder, for further registration.</returns>
    [Obsolete("Renamed to AddDataAuditingForAspNetCore in 3.0.0. This alias will be removed in a future major version.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IAuditingBuilder AddSimformAuditingForAspNetCore(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AspNetCoreAuditOptions>? configureAspNetCore = null) =>
        services.AddDataAuditingForAspNetCore(configuration, configureAspNetCore);

    private static IAuditingBuilder Configure(
        IServiceCollection services,
        IAuditingBuilder builder,
        Action<AspNetCoreAuditOptions>? configureAspNetCore)
    {
        var options = services.AddOptions<AspNetCoreAuditOptions>().ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AspNetCoreAuditOptions>, AspNetCoreAuditOptionsValidator>());
        if (configureAspNetCore is not null)
        {
            options.Configure(configureAspNetCore);
        }

        services.AddHttpContextAccessor();

        // Replace rather than TryAdd: the core registers null-object defaults, and reaching this
        // method is an explicit statement that the HTTP-backed ones are wanted.
        services.RemoveAll<ICurrentUserProvider>();
        services.RemoveAll<ICorrelationIdProvider>();
        services.AddScoped<ICurrentUserProvider, HttpContextCurrentUserProvider>();
        services.AddScoped<ICorrelationIdProvider, HttpContextCorrelationIdProvider>();

        return builder;
    }
}

/// <summary>
/// Adds the correlation middleware to the request pipeline.
/// </summary>
public static class AuditingApplicationBuilderExtensions
{
    /// <summary>
    /// Establishes a correlation identifier for each request.
    /// </summary>
    /// <param name="app">The application builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <remarks>
    /// Register this early — before authentication and endpoints — so that everything downstream,
    /// including failures, is correlated.
    /// </remarks>
    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<CorrelationIdMiddleware>();
    }
}
