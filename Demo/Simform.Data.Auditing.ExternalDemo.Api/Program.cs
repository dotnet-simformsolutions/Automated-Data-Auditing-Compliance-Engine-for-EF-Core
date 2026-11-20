using Microsoft.EntityFrameworkCore;
using Simform.Data.Auditing;
using Simform.Data.Auditing.ExternalDemo.Api.Data;
using Simform.Data.Auditing.ExternalDemo.Api.Providers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "Simform.Data.Auditing — external demo",
        Version = "v1",
        Description =
            "A standalone Department/Employee HR API. Simform.Data.Auditing (including its "
            + "built-in ASP.NET Core integration) is consumed here as an ordinary NuGet package "
            + "(PackageReference, not ProjectReference) — see this project's own "
            + "Simform.Data.Auditing.ExternalDemo.slnx, which is entirely separate from the "
            + "package's own solution. No controller in this project contains any audit code; "
            + "every write produces AuditEntry rows automatically. GET /api/audits and "
            + "GET /api/audits/{entityType}/{entityId} read the trail back.",
    });
});

// ── Auditing, configured entirely through dependency injection ────────────────────────────────
//
// 1. AddDataAuditingForAspNetCore registers the pipeline plus the default ASP.NET Core
//    providers (HttpContext-claims-based user, header/trace-based correlation id).
builder.Services.AddDataAuditingForAspNetCore(
    configureAuditing: options =>
    {
        options.SourceName = "Simform.Data.Auditing.ExternalDemo.Api";

        // Common secret names (Password, Token, ApiKey, ...) are masked by default (see the
        // package's SENSITIVE-DATA.md). Salary is not a secret name, so Employee.Salary is masked
        // explicitly via IsAuditMasked() in HrDbContext.OnModelCreating.
    },
    configureAspNetCore: options =>
    {
        options.CorrelationHeader = "X-Correlation-ID";

        // The walkthrough groups several requests under one X-Correlation-ID it chooses. The
        // package ignores that client-chosen header by default (a caller could otherwise file its
        // changes under another request's id), so the demo opts in — in Development only, like
        // its X-Dev-User header. Behind a real gateway, enable it only if the gateway sets the
        // header and strips it from client requests.
        options.TrustInboundCorrelationHeader = builder.Environment.IsDevelopment();
    });

// 2. In Development only, override the default user provider with one that reads an X-Dev-User
//    header, so this demo can simulate different users without standing up real authentication.
//    Registered last, so it wins over the HttpContextCurrentUserProvider the line above already
//    registered. In any other environment the header is ignored and the user comes from the
//    authenticated principal — see Providers/DevelopmentCurrentUserProvider.cs.
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<ICurrentUserProvider, DevelopmentCurrentUserProvider>();
}

// 3. Attach the interceptors. The (sp, options) overload keeps the interceptor scoped, so the
//    scoped user provider above is resolved per request rather than captured once.
builder.Services.AddDbContext<HrDbContext>((sp, options) => options
    .UseSqlServer(builder.Configuration.GetConnectionString("Hr"))
    .AddDataAuditing(sp));

var app = builder.Build();

// Correlates every request before anything else runs, including a failure.
app.UseCorrelationId();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Simform.Data.Auditing external demo v1");
    });

    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<HrDbContext>();
    await db.Database.MigrateAsync();
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).WithTags("Diagnostics");
app.MapControllers();

await app.RunAsync();
