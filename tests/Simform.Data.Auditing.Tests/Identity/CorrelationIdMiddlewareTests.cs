using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Simform.Data.Auditing.AspNetCore;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// <see cref="CorrelationIdMiddleware"/>: establishes one correlation id per request, before
/// anything downstream — including a failure — runs.
/// </summary>
public sealed class CorrelationIdMiddlewareTests
{
    [Fact]
    public async Task Resolved_id_is_stashed_for_downstream_providers_to_read()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "req-1";

        string? seenInsideThePipeline = null;
        var middleware = CreateMiddleware(next: ctx =>
        {
            seenInsideThePipeline =
                ctx.Items[HttpContextCorrelationIdProvider.HttpContextItemKey] as string;

            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        seenInsideThePipeline.ShouldBe("req-1");
    }

    [Fact]
    public async Task Id_is_echoed_on_the_response_by_default()
    {
        var context = new DefaultHttpContext();
        var responseFeature = new RecordingHttpResponseFeature();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Request.Headers["X-Correlation-ID"] = "req-2";

        var middleware = CreateMiddleware(next: _ => Task.CompletedTask);
        await middleware.InvokeAsync(context);

        // OnStarting callbacks fire when the response actually starts, which on a bare
        // DefaultHttpContext with no real host means driving the registered feature directly.
        await responseFeature.FireOnStartingAsync();

        responseFeature.Headers["X-Correlation-ID"].ToString().ShouldBe("req-2");
    }

    [Fact]
    public async Task Echoing_can_be_turned_off()
    {
        var context = new DefaultHttpContext();
        var responseFeature = new RecordingHttpResponseFeature();
        context.Features.Set<IHttpResponseFeature>(responseFeature);
        context.Request.Headers["X-Correlation-ID"] = "req-3";

        var middleware = CreateMiddleware(
            next: _ => Task.CompletedTask,
            configure: o => o.EchoCorrelationHeader = false);

        await middleware.InvokeAsync(context);
        await responseFeature.FireOnStartingAsync();

        responseFeature.Headers.ContainsKey("X-Correlation-ID").ShouldBeFalse();
    }

    [Fact]
    public async Task An_id_is_established_even_when_downstream_throws()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "req-4";

        string? seenBeforeTheThrow = null;
        var middleware = CreateMiddleware(next: ctx =>
        {
            seenBeforeTheThrow = ctx.Items[HttpContextCorrelationIdProvider.HttpContextItemKey] as string;
            throw new InvalidOperationException("downstream failure");
        });

        // Registering this early in the pipeline is the point: a request that fails must still be
        // correlated, in the logs and in whatever the exception handler writes.
        await Should.ThrowAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));
        seenBeforeTheThrow.ShouldBe("req-4");
    }

    private static CorrelationIdMiddleware CreateMiddleware(
        RequestDelegate next,
        Action<AspNetCoreAuditOptions>? configure = null)
    {
        var options = new AspNetCoreAuditOptions { TrustInboundCorrelationHeader = true };
        configure?.Invoke(options);

        return new CorrelationIdMiddleware(
            next, Options.Create(options), NullLogger<CorrelationIdMiddleware>.Instance);
    }

    /// <summary>
    /// A minimal <see cref="IHttpResponseFeature"/> that records the <c>OnStarting</c> callback
    /// instead of firing it automatically, so a test can drive it deterministically — a bare
    /// <see cref="DefaultHttpContext"/> has no real server pipeline to fire it for us.
    /// </summary>
    private sealed class RecordingHttpResponseFeature : IHttpResponseFeature
    {
        private Func<object, Task>? _callback;
        private object? _state;

        public int StatusCode { get; set; } = 200;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
            _callback = callback;
            _state = state;
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
        }

        public async Task FireOnStartingAsync()
        {
            if (_callback is not null)
            {
                await _callback(_state!);
            }

            HasStarted = true;
        }
    }
}
