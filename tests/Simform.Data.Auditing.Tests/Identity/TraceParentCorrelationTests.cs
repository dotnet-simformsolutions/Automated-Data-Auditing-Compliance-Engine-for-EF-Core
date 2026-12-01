using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Simform.Data.Auditing.AspNetCore;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Identity;

/// <summary>
/// A caller-supplied <c>traceparent</c> must not decide the correlation id by default, just as the
/// correlation header does not (AUD-001). Runs through the real hosting pipeline, which is what
/// continues an inbound <c>traceparent</c> into <see cref="Activity.Current"/>.
/// </summary>
[Collection(ActivityListenerTests.Name)]
public sealed class TraceParentCorrelationTests
{
    // A trace id another request used; it is echoed in response headers and logs, so it is not secret.
    private const string VictimTraceId = "16d9d8b92b23444fd39d1d24256f7127";
    private const string TraceParent = "00-" + VictimTraceId + "-00f067aa0ba902b7-01";

    [Fact]
    public async Task A_caller_chosen_traceparent_is_not_adopted_as_the_correlation_id_by_default()
    {
        await using var app = await AuditedApp.StartAsync(trustTraceParent: false);

        var response = await app.SaveAsync(TraceParent);

        response.CorrelationId.ShouldNotBe(VictimTraceId);
        response.EchoedHeader.ShouldBe(response.CorrelationId);

        var record = (await app.GetAuditEntriesAsync()).ShouldHaveSingleItem();
        record.CorrelationId.ShouldBe(response.CorrelationId);
        record.CorrelationId.ShouldNotBe(VictimTraceId);

        // The trace is still joinable: the raw trace id is kept in its own column.
        record.TraceId.ShouldBe(VictimTraceId);
    }

    [Fact]
    public async Task A_caller_chosen_traceparent_is_adopted_when_trusted()
    {
        await using var app = await AuditedApp.StartAsync(trustTraceParent: true);

        var response = await app.SaveAsync(TraceParent);

        response.CorrelationId.ShouldBe(VictimTraceId);
        (await app.GetAuditEntriesAsync()).ShouldHaveSingleItem().CorrelationId.ShouldBe(VictimTraceId);
    }

    [Fact]
    public async Task A_trace_the_server_started_is_still_used_as_the_correlation_id()
    {
        await using var app = await AuditedApp.StartAsync(trustTraceParent: false);

        var response = await app.SaveAsync(traceParent: null);

        var record = (await app.GetAuditEntriesAsync()).ShouldHaveSingleItem();
        record.TraceId.ShouldNotBeNull();
        record.CorrelationId.ShouldBe(record.TraceId);
        response.CorrelationId.ShouldBe(record.TraceId);
    }

    [Fact]
    public void A_continued_trace_is_detected_from_the_header_even_without_a_remote_parent_flag()
    {
        // A host that re-parents the activity from the header without marking it remote.
        var context = new DefaultHttpContext();
        context.Request.Headers["traceparent"] = TraceParent;

        using var activity = new Activity("request").SetParentId(TraceParent).Start();
        activity.TraceId.ToHexString().ShouldBe(VictimTraceId);

        var id = HttpContextCorrelationIdProvider.Resolve(context, new AspNetCoreAuditOptions());

        id.ShouldNotBe(VictimTraceId);
        Should.NotThrow(() => Guid.ParseExact(id, "D"));
    }

    private sealed record SaveResponse(string CorrelationId, string? EchoedHeader);

    private sealed class AuditedApp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly SqliteConnection _connection;
        private readonly ActivityListener _listener;

        private AuditedApp(WebApplication app, SqliteConnection connection, ActivityListener listener)
        {
            _app = app;
            _connection = connection;
            _listener = listener;
        }

        public static async Task<AuditedApp> StartAsync(bool trustTraceParent)
        {
            // Samples the hosting activity, as any tracing setup (OpenTelemetry, App Insights) would.
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(listener);

            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDataAuditingForAspNetCore(
                configureAuditing: o => o.SourceName = "tests",
                configureAspNetCore: o => o.TrustInboundTraceParent = trustTraceParent);
            builder.Services.AddDbContext<TestDbContext>((sp, o) => o.UseSqlite(connection).AddDataAuditing(sp));

            var app = builder.Build();
            app.UseCorrelationId();
            app.MapPost("/gadgets", async (TestDbContext db, HttpContext http) =>
            {
                db.Gadgets.Add(new Gadget { Id = Guid.CreateVersion7(), Label = "change" });
                await db.SaveChangesAsync();
                return Results.Ok(http.Items[HttpContextCorrelationIdProvider.HttpContextItemKey]);
            });

            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
            }

            await app.StartAsync();
            return new AuditedApp(app, connection, listener);
        }

        public async Task<SaveResponse> SaveAsync(string? traceParent)
        {
            using var client = _app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/gadgets");
            if (traceParent is not null)
            {
                request.Headers.Add("traceparent", traceParent);
            }

            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var correlationId = await response.Content.ReadFromJsonAsync<string>();
            var echoed = response.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.Single() : null;
            return new SaveResponse(correlationId!, echoed);
        }

        public async Task<List<AuditEntry>> GetAuditEntriesAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TestDbContext>()
                .Set<AuditEntry>().AsNoTracking().ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            await _connection.DisposeAsync();
            _listener.Dispose();
        }
    }
}

/// <summary>
/// Tests that register a process-wide <see cref="ActivityListener"/> run one at a time, so a
/// listener from one test cannot change which activities another test sees.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ActivityListenerTests
{
    /// <summary>The collection name.</summary>
    public const string Name = "Activity listeners";
}
