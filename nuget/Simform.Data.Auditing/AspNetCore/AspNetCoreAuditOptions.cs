using System.Security.Claims;

namespace Simform.Data.Auditing.AspNetCore;

/// <summary>
/// Configures how the acting user and the correlation identifier are read from an HTTP request.
/// </summary>
public sealed class AspNetCoreAuditOptions
{
    /// <summary>The configuration section this binds to by convention.</summary>
    public const string SectionName = "Auditing:AspNetCore";

    /// <summary>The request header carrying an inbound correlation identifier.</summary>
    public string CorrelationHeader { get; set; } = "X-Correlation-ID";

    /// <summary>Whether to echo the correlation identifier back on the response.</summary>
    public bool EchoCorrelationHeader { get; set; } = true;

    /// <summary>
    /// Whether an inbound <see cref="CorrelationHeader"/> is adopted as the correlation identifier.
    /// Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// The header is caller-controlled. It is length- and character-checked, so it cannot inject
    /// anything, but a caller can still pick a value another request used and make its own changes
    /// appear in that request's <c>WHERE CorrelationId = @id</c> results. Off by default, the
    /// identifier comes from a server-started W3C trace, the request's trace identifier, or a
    /// generated value — see <see cref="TrustInboundTraceParent"/> for a trace continued from the
    /// caller. Set this to <see langword="true"/> only behind a gateway you trust to set — and to
    /// strip from client requests — the header.
    /// </remarks>
    public bool TrustInboundCorrelationHeader { get; set; }

    /// <summary>
    /// Whether a W3C trace id continued from an inbound <c>traceparent</c> (or <c>Request-Id</c>)
    /// header may be used as the correlation identifier. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// ASP.NET Core starts the request activity as a child of any inbound <c>traceparent</c>, so its
    /// trace id is exactly as caller-controlled as <see cref="CorrelationHeader"/>. With this off, a
    /// continued trace id is not adopted as the correlation id — a fresh server-generated value is
    /// used instead — while the raw trace id is still recorded in the audit row's <c>TraceId</c>
    /// column, so audit rows remain pivotable into the distributed trace. A trace the server started
    /// itself is still used as the correlation id. Set this to <see langword="true"/> only when every
    /// caller that can reach the application is trusted to propagate trace context — typically
    /// behind a gateway that strips or regenerates <c>traceparent</c> on client requests.
    /// </remarks>
    public bool TrustInboundTraceParent { get; set; }

    /// <summary>
    /// The maximum accepted length of an inbound correlation identifier.
    /// </summary>
    /// <remarks>
    /// The header is attacker-controlled, so it is length- and character-checked before being stored
    /// or written to a log.
    /// </remarks>
    public int MaxCorrelationIdLength { get; set; } = 128;

    /// <summary>
    /// Claim types consulted, in order, for the user identifier.
    /// </summary>
    /// <remarks>
    /// <c>sub</c> comes first because it is the OpenID Connect subject identifier and is stable;
    /// <see cref="ClaimTypes.NameIdentifier"/> is the mapped equivalent under the default claim
    /// mapping.
    /// </remarks>
    public IList<string> UserIdClaimTypes { get; } =
    [
        "sub",
        ClaimTypes.NameIdentifier,
    ];

    /// <summary>Claim types consulted, in order, for the user display name.</summary>
    public IList<string> UserNameClaimTypes { get; } =
    [
        "preferred_username",
        "name",
        ClaimTypes.Name,
        ClaimTypes.Email,
    ];

    /// <summary>Claim types consulted, in order, for the tenant identifier.</summary>
    public IList<string> TenantClaimTypes { get; } =
    [
        "tid",
        "tenant_id",
        "tenantId",
    ];
}
