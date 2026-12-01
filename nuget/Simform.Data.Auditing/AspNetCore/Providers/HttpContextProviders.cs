using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Simform.Data.Auditing.AspNetCore;

/// <summary>
/// Resolves the acting user from <see cref="HttpContext.User"/>.
/// </summary>
/// <param name="httpContextAccessor">Provides access to the current request.</param>
/// <param name="options">The claim types to consult.</param>
[AuditScopeIndependent]
public sealed class HttpContextCurrentUserProvider(
    IHttpContextAccessor httpContextAccessor,
    IOptions<AspNetCoreAuditOptions> options) : ICurrentUserProvider
{
    private readonly AspNetCoreAuditOptions _options = options.Value;

    /// <inheritdoc />
    /// <remarks>
    /// Returns <see langword="null"/> outside a request, or when the caller is unauthenticated. The
    /// audit record then records no user, which is honest — inventing an "anonymous" principal would
    /// make an unauthenticated write indistinguishable from one by a user of that name.
    /// </remarks>
    public AuditUser? GetCurrentUser()
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity is not { IsAuthenticated: true })
        {
            return null;
        }

        var userId = FindFirst(principal, _options.UserIdClaimTypes);
        if (string.IsNullOrEmpty(userId))
        {
            return null;
        }

        return new AuditUser(
            userId,
            FindFirst(principal, _options.UserNameClaimTypes),
            FindFirst(principal, _options.TenantClaimTypes));
    }

    private static string? FindFirst(ClaimsPrincipal principal, IList<string> claimTypes)
    {
        for (var i = 0; i < claimTypes.Count; i++)
        {
            var value = principal.FindFirstValue(claimTypes[i]);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>
/// Resolves the correlation identifier for the current request.
/// </summary>
/// <param name="httpContextAccessor">Provides access to the current request.</param>
/// <param name="options">The header name and validation limits.</param>
/// <remarks>
/// Resolution order, first hit wins: the value stashed by <c>CorrelationIdMiddleware</c>, the
/// inbound header (only when <see cref="AspNetCoreAuditOptions.TrustInboundCorrelationHeader"/>), the
/// current activity's W3C trace identifier (a trace continued from the caller's <c>traceparent</c>
/// only when <see cref="AspNetCoreAuditOptions.TrustInboundTraceParent"/>; otherwise a generated
/// value), the request trace identifier, then a freshly generated value.
/// </remarks>
[AuditScopeIndependent]
public sealed class HttpContextCorrelationIdProvider(
    IHttpContextAccessor httpContextAccessor,
    IOptions<AspNetCoreAuditOptions> options) : ICorrelationIdProvider
{
    /// <summary>The key under which the middleware stores the resolved identifier.</summary>
    public const string HttpContextItemKey = "Simform.Auditing.CorrelationId";

    private readonly AspNetCoreAuditOptions _options = options.Value;

    /// <inheritdoc />
    public string GetCorrelationId()
    {
        var httpContext = httpContextAccessor.HttpContext;

        if (httpContext is not null
            && httpContext.Items.TryGetValue(HttpContextItemKey, out var stashed)
            && stashed is string existing
            && existing.Length > 0)
        {
            return existing;
        }

        return Resolve(httpContext, _options);
    }

    /// <summary>
    /// Resolves the identifier for a request, applying the full fallback chain.
    /// </summary>
    /// <param name="httpContext">The request, or <see langword="null"/> outside one.</param>
    /// <param name="options">The header name and validation limits.</param>
    internal static string Resolve(HttpContext? httpContext, AspNetCoreAuditOptions options)
    {
        if (httpContext is not null
            && options.TrustInboundCorrelationHeader
            && httpContext.Request.Headers.TryGetValue(options.CorrelationHeader, out var header))
        {
            var candidate = header.ToString();
            if (IsAcceptable(candidate, options.MaxCorrelationIdLength))
            {
                return candidate;
            }
        }

        // Preferring the trace id is what makes an audit row pivotable into the distributed trace
        // that produced it.
        var activity = Activity.Current;
        if (activity is not null && activity.IdFormat == ActivityIdFormat.W3C)
        {
            var traceId = activity.TraceId.ToHexString();
            if (options.TrustInboundTraceParent || !IsContinuedFromCaller(httpContext, activity, traceId))
            {
                return traceId;
            }

            // The trace id was chosen by the caller through traceparent. Adopting it would let a
            // client file its changes under another request's id, exactly what distrusting the
            // correlation header prevents. The raw trace id still lands in the TraceId column.
            return Guid.CreateVersion7().ToString("D");
        }

        if (httpContext is not null && !string.IsNullOrEmpty(httpContext.TraceIdentifier))
        {
            return httpContext.TraceIdentifier;
        }

        return Guid.CreateVersion7().ToString("D");
    }

    /// <summary>
    /// Whether the current trace was continued from trace context the caller supplied.
    /// </summary>
    /// <remarks>
    /// Two signals, either is enough: the root activity has a remote parent, or the inbound
    /// propagation header (as read by <see cref="DistributedContextPropagator.Current"/>) carries the
    /// same trace id. The second covers hosts that re-parent the activity without flagging it remote.
    /// </remarks>
    private static bool IsContinuedFromCaller(HttpContext? httpContext, Activity activity, string traceId)
    {
        var root = activity;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        if (root.HasRemoteParent)
        {
            return true;
        }

        if (httpContext is null)
        {
            return false;
        }

        DistributedContextPropagator.Current.ExtractTraceIdAndState(
            httpContext.Request.Headers,
            static (object? carrier, string fieldName, out string? fieldValue, out IEnumerable<string>? fieldValues) =>
            {
                fieldValues = null;
                fieldValue = carrier is IHeaderDictionary headers
                    && headers.TryGetValue(fieldName, out var value)
                    && value.Count > 0
                        ? value.ToString()
                        : null;
            },
            out var inboundTraceParent,
            out _);

        return inboundTraceParent is not null
            && inboundTraceParent.Contains(traceId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validates an inbound correlation identifier.
    /// </summary>
    /// <remarks>
    /// The header is attacker-controlled. An unbounded or control-character-laden value would flow
    /// straight into logs and into an indexed database column, so it is rejected rather than
    /// sanitised — a caller sending rubbish gets a generated identifier instead.
    /// </remarks>
    private static bool IsAcceptable(string value, int maxLength)
    {
        if (value.Length == 0 || value.Length > maxLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            var allowed = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }
}
