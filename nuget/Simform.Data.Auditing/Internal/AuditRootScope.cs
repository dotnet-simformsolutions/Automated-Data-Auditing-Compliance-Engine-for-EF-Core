using Microsoft.Extensions.DependencyInjection;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// Remembers the root service provider, so <c>AddDataAuditing(sp)</c> can tell when it is being
/// handed the root rather than a scope, and owns the one long-lived scope that shared-options
/// contexts (pooling, singleton factories) resolve their interceptor from.
/// </summary>
/// <remarks>
/// Registered as a singleton through a factory: the provider a singleton factory receives is the
/// container's root scope, which is the same object a pooled context's options callback receives.
/// </remarks>
internal sealed class AuditRootScope(IServiceProvider root) : IDisposable, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private AsyncServiceScope? _shared;

    public bool IsRoot(IServiceProvider candidate) => ReferenceEquals(candidate, root);

    /// <summary>
    /// The provider for interceptors shared by every scope. A real scope, so that resolving scoped
    /// services from it passes scope validation; disposed with the container.
    /// </summary>
    public IServiceProvider Shared
    {
        get
        {
            lock (_gate)
            {
                _shared ??= root.CreateAsyncScope();
                return _shared.Value.ServiceProvider;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            (_shared as IDisposable)?.Dispose();
            _shared = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        AsyncServiceScope? shared;
        lock (_gate)
        {
            shared = _shared;
            _shared = null;
        }

        if (shared is { } scope)
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }
}
