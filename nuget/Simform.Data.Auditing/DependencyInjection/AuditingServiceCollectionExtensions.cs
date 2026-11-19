using System.ComponentModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing;
using Simform.Data.Auditing.Interception;
using Simform.Data.Auditing.Internal;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the auditing pipeline.
/// </summary>
public static class AuditingServiceCollectionExtensions
{
    /// <summary>
    /// Registers auditing services and returns a builder for the host-specific pieces.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional options configuration.</param>
    /// <returns>A builder for registering user, correlation, sink and failure handler services.</returns>
    public static IAuditingBuilder AddDataAuditing(
        this IServiceCollection services,
        Action<AuditOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var optionsBuilder = services.AddOptions<AuditOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        return AddCore(services);
    }

    /// <summary>
    /// Registers auditing services, binding options from configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section to bind, typically <c>Auditing</c>.</param>
    /// <param name="configure">Optional code-based configuration applied after binding.</param>
    /// <returns>A builder for registering user, correlation, sink and failure handler services.</returns>
    public static IAuditingBuilder AddDataAuditing(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AuditOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var optionsBuilder = services.AddOptions<AuditOptions>().Bind(configuration);
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        return AddCore(services);
    }

    /// <summary>Former name of <see cref="AddDataAuditing(IServiceCollection, Action{AuditOptions}?)"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional options configuration.</param>
    /// <returns>A builder for registering user, correlation, sink and failure handler services.</returns>
    [Obsolete("Renamed to AddDataAuditing in 3.0.0. This alias will be removed in a future major version.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IAuditingBuilder AddSimformAuditing(
        this IServiceCollection services,
        Action<AuditOptions>? configure = null) =>
        services.AddDataAuditing(configure);

    /// <summary>Former name of <see cref="AddDataAuditing(IServiceCollection, IConfiguration, Action{AuditOptions}?)"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The section to bind, typically <c>Auditing</c>.</param>
    /// <param name="configure">Optional code-based configuration applied after binding.</param>
    /// <returns>A builder for registering user, correlation, sink and failure handler services.</returns>
    [Obsolete("Renamed to AddDataAuditing in 3.0.0. This alias will be removed in a future major version.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IAuditingBuilder AddSimformAuditing(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<AuditOptions>? configure = null) =>
        services.AddDataAuditing(configuration, configure);

    private static AuditingBuilder AddCore(IServiceCollection services)
    {
        // A bad value from configuration fails at startup, not on the first audited save.
        services.AddOptions<AuditOptions>().ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AuditOptions>, AuditOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISensitivePropertyPolicy, DefaultSensitivePropertyPolicy>();
        services.TryAddSingleton<AuditPlanCache>();
        services.TryAddSingleton<AuditJsonSerializer>();
        services.TryAddSingleton<IAuditTransactionStrategy, DefaultAuditTransactionStrategy>();
        services.TryAddSingleton<AuditImmutabilityInterceptor>();
        services.TryAddSingleton(static sp => new AuditRootScope(sp));

        services.TryAddScoped<ICurrentUserProvider, NullCurrentUserProvider>();
        services.TryAddScoped<ICorrelationIdProvider, ActivityCorrelationIdProvider>();
        services.TryAddScoped<IAuditSink, DbContextAuditSink>();

        services.TryAddScoped<AuditedBulkOperations>();

        // Scoped, deliberately. Registered as a singleton it would capture the first request's user
        // provider and attribute every subsequent change to that user.
        services.TryAddScoped<AuditSaveChangesInterceptor>();

        return new AuditingBuilder(services);
    }
}

/// <summary>
/// Registers the host-specific parts of the auditing pipeline.
/// </summary>
public interface IAuditingBuilder
{
    /// <summary>The underlying service collection.</summary>
    IServiceCollection Services { get; }
}

/// <summary>Fluent registration helpers for <see cref="IAuditingBuilder"/>.</summary>
public static class AuditingBuilderExtensions
{
    /// <summary>Registers the current-user provider, replacing the default.</summary>
    /// <typeparam name="TProvider">The provider type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IAuditingBuilder WithCurrentUser<TProvider>(this IAuditingBuilder builder)
        where TProvider : class, ICurrentUserProvider
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddScoped<ICurrentUserProvider, TProvider>();
        return builder;
    }

    /// <summary>Registers the correlation-id provider, replacing the default.</summary>
    /// <typeparam name="TProvider">The provider type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IAuditingBuilder WithCorrelationId<TProvider>(this IAuditingBuilder builder)
        where TProvider : class, ICorrelationIdProvider
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddScoped<ICorrelationIdProvider, TProvider>();
        return builder;
    }

    /// <summary>Registers the sink, replacing the default.</summary>
    /// <typeparam name="TSink">The sink type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IAuditingBuilder WithSink<TSink>(this IAuditingBuilder builder)
        where TSink : class, IAuditSink
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddScoped<IAuditSink, TSink>();
        return builder;
    }

    /// <summary>
    /// Registers the failure handler. Required when using <see cref="AuditFailureMode.FailOpen"/>.
    /// </summary>
    /// <typeparam name="THandler">The handler type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IAuditingBuilder WithFailureHandler<THandler>(this IAuditingBuilder builder)
        where THandler : class, IAuditFailureHandler
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddScoped<IAuditFailureHandler, THandler>();
        return builder;
    }

    /// <summary>Adds a metadata enricher. Several may be registered.</summary>
    /// <typeparam name="TEnricher">The enricher type.</typeparam>
    /// <param name="builder">The builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IAuditingBuilder WithEnricher<TEnricher>(this IAuditingBuilder builder)
        where TEnricher : class, IAuditMetadataEnricher
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddScoped<IAuditMetadataEnricher, TEnricher>();
        return builder;
    }
}

internal sealed class AuditingBuilder(IServiceCollection services) : IAuditingBuilder
{
    public IServiceCollection Services { get; } = services;
}
