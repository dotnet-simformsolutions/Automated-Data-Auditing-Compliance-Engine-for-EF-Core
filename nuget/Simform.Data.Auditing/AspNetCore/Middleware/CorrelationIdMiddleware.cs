using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Simform.Data.Auditing.AspNetCore;

/// <summary>
/// Establishes one correlation identifier per request and makes it visible to logs, the response
/// and the auditing pipeline.
/// </summary>
/// <param name="next">The next middleware.</param>
/// <param name="options">The header name and validation limits.</param>
/// <param name="logger">The logger whose scope the identifier is pushed into.</param>
public sealed class CorrelationIdMiddleware(
    RequestDelegate next,
    IOptions<AspNetCoreAuditOptions> options,
    ILogger<CorrelationIdMiddleware> logger)
{
    private readonly AspNetCoreAuditOptions _options = options.Value;

    /// <summary>Runs the middleware.</summary>
    /// <param name="context">The current request.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var correlationId = HttpContextCorrelationIdProvider.Resolve(context, _options);
        context.Items[HttpContextCorrelationIdProvider.HttpContextItemKey] = correlationId;

        if (_options.EchoCorrelationHeader)
        {
            // Registered on the response starting callback so it is set before headers are flushed,
            // whatever the endpoint does.
            context.Response.OnStarting(static state =>
            {
                var (response, header, value) = ((HttpResponse, string, string))state;
                response.Headers[header] = value;
                return Task.CompletedTask;
            },
            (context.Response, _options.CorrelationHeader, correlationId));
        }

        // Logs, traces and audit rows then all carry the same value.
        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        {
            await next(context).ConfigureAwait(false);
        }
    }
}
