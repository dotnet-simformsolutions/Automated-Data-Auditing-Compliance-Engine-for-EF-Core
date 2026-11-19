using System.Diagnostics;

namespace Simform.Data.Auditing;

/// <summary>
/// The fallback user provider, used when the host has registered nothing else.
/// </summary>
/// <remarks>
/// Returns <see langword="null"/> rather than a placeholder principal. An audit trail that admits it
/// does not know who acted is more useful than one that confidently says "anonymous".
/// </remarks>
[AuditScopeIndependent]
public sealed class NullCurrentUserProvider : ICurrentUserProvider
{
    /// <inheritdoc />
    public AuditUser? GetCurrentUser() => null;
}

/// <summary>
/// A user provider returning a fixed principal, for migrations, seeding and background jobs.
/// </summary>
/// <param name="user">The principal to attribute changes to.</param>
[AuditScopeIndependent]
public sealed class StaticCurrentUserProvider(AuditUser user) : ICurrentUserProvider
{
    /// <inheritdoc />
    public AuditUser? GetCurrentUser() => user;
}

/// <summary>
/// A user provider backed by an ambient value, for workers and message consumers.
/// </summary>
/// <remarks>
/// Set the user at the message-handling boundary with <see cref="AuditContext.SetUser"/>, the same
/// way ASP.NET Core sets it at the request boundary.
/// </remarks>
[AuditScopeIndependent]
public sealed class AmbientCurrentUserProvider : ICurrentUserProvider
{
    /// <inheritdoc />
    public AuditUser? GetCurrentUser() => AuditContext.CurrentUser;
}

/// <summary>
/// Ambient auditing context for hosts with no request pipeline to hang a scoped service on —
/// background workers, message consumers, console applications and tests.
/// </summary>
/// <remarks>
/// ASP.NET Core has a natural per-request scope, so <c>HttpContextCurrentUserProvider</c> and
/// friends read <c>HttpContext</c> directly and need nothing from here. A worker processing one
/// message at a time, or a console tool running one operation, has no such scope by default — this
/// is what gives it one, using <see cref="AsyncLocal{T}"/> so the value flows with the async call
/// chain and never leaks across concurrently processed messages.
/// </remarks>
public static class AuditContext
{
    private static readonly AsyncLocal<AuditUser?> UserFlag = new();
    private static readonly AsyncLocal<string?> CorrelationFlag = new();

    /// <summary>The user set for the current asynchronous flow.</summary>
    public static AuditUser? CurrentUser => UserFlag.Value;

    /// <summary>The correlation identifier set for the current asynchronous flow.</summary>
    public static string? CurrentCorrelationId => CorrelationFlag.Value;

    /// <summary>Sets the user for the current asynchronous flow.</summary>
    /// <param name="user">The user, or <see langword="null"/> to clear it.</param>
    public static void SetUser(AuditUser? user) => UserFlag.Value = user;

    /// <summary>Sets the correlation identifier for the current asynchronous flow.</summary>
    /// <param name="correlationId">The identifier, or <see langword="null"/> to clear it.</param>
    public static void SetCorrelationId(string? correlationId) => CorrelationFlag.Value = correlationId;

    /// <summary>
    /// Sets the user and correlation id for the current asynchronous flow until the returned scope
    /// is disposed, then restores whatever was set before.
    /// </summary>
    /// <param name="user">The user to attribute changes to, or <see langword="null"/> for none.</param>
    /// <param name="correlationId">
    /// The correlation id for this unit of work, or <see langword="null"/> to let
    /// <see cref="ActivityCorrelationIdProvider"/> fall back to the current trace, or generate one.
    /// </param>
    /// <remarks>
    /// The idiomatic way to bound one message, job run or console operation:
    /// <code>
    /// await using var consumer = ...;
    /// await foreach (var message in consumer.ReadAllAsync(ct))
    /// {
    ///     using (AuditContext.BeginScope(
    ///         new AuditUser($"worker:{message.QueueName}"), message.MessageId))
    ///     {
    ///         await handler.HandleAsync(message, ct);   // SaveChanges inside here is attributed
    ///     }
    /// }
    /// </code>
    /// Restoring rather than clearing on dispose means scopes nest correctly: a job that calls into
    /// a helper which opens its own inner scope sees the outer values again once the inner one ends.
    /// </remarks>
    public static IDisposable BeginScope(AuditUser? user, string? correlationId = null) =>
        new Scope(user, correlationId);

    private sealed class Scope : IDisposable
    {
        private readonly AuditUser? _previousUser;
        private readonly string? _previousCorrelationId;
        private bool _disposed;

        public Scope(AuditUser? user, string? correlationId)
        {
            _previousUser = UserFlag.Value;
            _previousCorrelationId = CorrelationFlag.Value;

            UserFlag.Value = user;
            CorrelationFlag.Value = correlationId;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UserFlag.Value = _previousUser;
            CorrelationFlag.Value = _previousCorrelationId;
        }
    }
}

/// <summary>
/// The default correlation provider: the current trace, then the ambient value, then a new id.
/// </summary>
/// <remarks>
/// Preferring <see cref="Activity.TraceId"/> is what makes an audit trail joinable to the
/// distributed trace that produced it.
/// </remarks>
[AuditScopeIndependent]
public sealed class ActivityCorrelationIdProvider : ICorrelationIdProvider
{
    /// <inheritdoc />
    public string GetCorrelationId()
    {
        var ambient = AuditContext.CurrentCorrelationId;
        if (!string.IsNullOrEmpty(ambient))
        {
            return ambient;
        }

        var activity = Activity.Current;
        if (activity is not null && activity.IdFormat == ActivityIdFormat.W3C)
        {
            return activity.TraceId.ToHexString();
        }

        // Version 7 GUIDs are time-ordered, so generated ids still sort usefully.
        return Guid.CreateVersion7().ToString("D");
    }
}
