using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing;
using Simform.Data.Auditing.Interception;
using Simform.Data.Auditing.Internal;

namespace Microsoft.EntityFrameworkCore;

/// <summary>
/// Attaches the auditing interceptors to a <see cref="DbContext"/>.
/// </summary>
public static class AuditingDbContextOptionsExtensions
{
    /// <summary>
    /// Adds the auditing interceptors, resolving them from the request scope.
    /// </summary>
    /// <param name="builder">The options builder.</param>
    /// <param name="serviceProvider">
    /// The scoped provider handed to the <c>AddDbContext</c> callback. This overload exists so the
    /// interceptor is resolved per scope rather than captured once.
    /// </param>
    /// <returns>The same builder, for chaining.</returns>
    /// <example>
    /// <code>
    /// services.AddDbContext&lt;AppDbContext&gt;((sp, o) => o
    ///     .UseSqlServer(connectionString)
    ///     .AddDataAuditing(sp));
    /// </code>
    /// </example>
    /// <remarks>
    /// <para>Always use this overload rather than constructing the interceptor yourself. A directly
    /// constructed interceptor is a singleton that captures the scoped services it was built with,
    /// so every audit row is attributed to whichever user happened to be first.</para>
    /// <para>When <paramref name="serviceProvider"/> is the root provider — <c>AddDbContextPool</c>,
    /// <c>AddPooledDbContextFactory</c>, a singleton <c>AddDbContextFactory</c>, or a context resolved
    /// outside any scope — the options are built once and shared, so one interceptor serves every
    /// scope. It is then resolved from a dedicated long-lived scope (so scope validation does not
    /// fail) and every provider it holds must be marked <see cref="AuditScopeIndependentAttribute"/>,
    /// as all of the package's own providers are; otherwise an
    /// <see cref="AuditingConfigurationException"/> is thrown here, before any save.</para>
    /// </remarks>
    public static DbContextOptionsBuilder AddDataAuditing(
        this DbContextOptionsBuilder builder,
        IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var root = serviceProvider.GetService<AuditRootScope>()
            ?? throw new AuditingConfigurationException(
                "The auditing services are not registered. Call services.AddDataAuditing(...) "
                + "before AddDbContext.");

        AuditSaveChangesInterceptor interceptor;
        if (root.IsRoot(serviceProvider))
        {
            interceptor = root.Shared.GetRequiredService<AuditSaveChangesInterceptor>();
            interceptor.EnsureSafeToShare(builder.Options.ContextType);
        }
        else
        {
            interceptor = serviceProvider.GetRequiredService<AuditSaveChangesInterceptor>();
        }

        return builder.AddInterceptors(
            interceptor,
            serviceProvider.GetRequiredService<AuditImmutabilityInterceptor>(),
            AuditSetBasedWriteGuard.Instance);
    }

    /// <summary>Former name of <see cref="AddDataAuditing(DbContextOptionsBuilder, IServiceProvider)"/>.</summary>
    /// <param name="builder">The options builder.</param>
    /// <param name="serviceProvider">The scoped provider handed to the <c>AddDbContext</c> callback.</param>
    /// <returns>The same builder, for chaining.</returns>
    [Obsolete("Renamed to AddDataAuditing in 3.0.0. This alias will be removed in a future major version.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static DbContextOptionsBuilder AddSimformAuditing(
        this DbContextOptionsBuilder builder,
        IServiceProvider serviceProvider) =>
        builder.AddDataAuditing(serviceProvider);
}
