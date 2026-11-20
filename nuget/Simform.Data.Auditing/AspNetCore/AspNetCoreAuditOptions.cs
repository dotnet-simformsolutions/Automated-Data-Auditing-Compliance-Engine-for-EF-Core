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
    /// identifier comes from the current W3C trace (which ASP.NET Core already continues from an
    /// inbound <c>traceparent</c>), the request's trace identifier, or a generated value. Set this to
    /// <see langword="true"/> only behind a gateway you trust to set — and to strip from client
    /// requests — the header.
    /// </remarks>
    public bool TrustInboundCorrelationHeader { get; set; }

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
