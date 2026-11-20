using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// <see cref="HttpContextCorrelationIdProvider"/>: the resolution chain that ensures every audit
/// record from one request shares a correlation id, and the validation that keeps an
/// attacker-controlled header out of the audit table.
/// </summary>
public sealed class HttpContextCorrelationIdProviderTests
{
    [Fact]
    public void A_valid_inbound_header_is_used_as_is()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "req-abc-123";

        Resolve(context).ShouldBe("req-abc-123");
    }

    [Fact]
    public void An_oversized_header_is_rejected_and_the_chain_falls_through()
    {
        var options = new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true, MaxCorrelationIdLength = 16 };
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = new string('a', 17);

        var id = HttpContextCorrelationIdProvider.Resolve(context, options);

        // The header is attacker-controlled; an oversized value must not reach an indexed database
        // column or a log line unchanged. With no Activity in scope, the next step in the chain is
        // the request's own trace identifier.
        id.ShouldNotBe(new string('a', 17));
        id.ShouldBe(context.TraceIdentifier);
    }

    [Theory]
    [InlineData("has a space")]
    [InlineData("has\ttab")]
    [InlineData("has\nnewline")]
    [InlineData("has\"quote")]
    [InlineData("has<script>")]
    public void A_header_with_disallowed_characters_is_rejected(string malicious)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = malicious;

        var id = Resolve(context);

        id.ShouldNotBe(malicious);
        id.ShouldBe(context.TraceIdentifier);
    }

    [Theory]
    [InlineData("abc-123_ABC.456:789")]
    public void A_header_with_only_allowed_characters_is_accepted(string value)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = value;

        Resolve(context).ShouldBe(value);
    }

    [Fact]
    public void With_no_header_and_no_activity_the_request_trace_identifier_is_used()
    {
        var context = new DefaultHttpContext();

        // DefaultHttpContext assigns a TraceIdentifier itself; that is the fallback exercised here,
        // one step before generating a fresh id.
        Resolve(context).ShouldBe(context.TraceIdentifier);
    }

    [Fact]
    public void With_no_request_at_all_a_value_is_still_generated()
    {
        var id = HttpContextCorrelationIdProvider.Resolve(httpContext: null, new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true });

        id.ShouldNotBeNullOrWhiteSpace();
        Should.NotThrow(() => Guid.ParseExact(id, "D"));
    }

    [Fact]
    public void The_configured_header_name_is_honoured()
    {
        var options = new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true, CorrelationHeader = "X-My-Trace" };
        var context = new DefaultHttpContext();
        context.Request.Headers["X-My-Trace"] = "custom-header-value";
        context.Request.Headers["X-Correlation-ID"] = "should-be-ignored";

        HttpContextCorrelationIdProvider.Resolve(context, options).ShouldBe("custom-header-value");
    }

    [Fact]
    public void The_instance_provider_prefers_the_value_stashed_by_the_middleware()
    {
        var context = new DefaultHttpContext();
        context.Items[HttpContextCorrelationIdProvider.HttpContextItemKey] = "stashed-by-middleware";

        // A header present on the request must not override what CorrelationIdMiddleware already
        // resolved and is using for the response and the logging scope — every consumer within one
        // request must agree on a single value.
        context.Request.Headers["X-Correlation-ID"] = "would-otherwise-win";

        var provider = new HttpContextCorrelationIdProvider(
            new HttpContextAccessor { HttpContext = context }, Options.Create(new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true }));

        provider.GetCorrelationId().ShouldBe("stashed-by-middleware");
    }

    [Fact]
    public void The_instance_provider_falls_back_to_Resolve_when_nothing_is_stashed()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "from-header";

        var provider = new HttpContextCorrelationIdProvider(
            new HttpContextAccessor { HttpContext = context }, Options.Create(new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true }));

        provider.GetCorrelationId().ShouldBe("from-header");
    }

    private static string Resolve(HttpContext context) =>
        HttpContextCorrelationIdProvider.Resolve(context, new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true });
}
