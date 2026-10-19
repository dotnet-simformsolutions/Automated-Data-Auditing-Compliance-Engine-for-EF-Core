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
            "A standalone Department/Employee HR API. Simform.Data.Auditing and "
            + "Simform.Data.Auditing.AspNetCore are consumed here as ordinary NuGet packages "
            + "(PackageReference, not ProjectReference) — see this project's own "
            + "Simform.Data.Auditing.ExternalDemo.sln, which is entirely separate from the "
            + "package's own solution. No controller in this project contains any audit code; "
            + "every write produces AuditEntry rows automatically. GET /api/audits and "
            + "GET /api/audits/{entityType}/{entityId} read the trail back.",
    });
});

// ── Auditing, configured entirely through dependency injection ────────────────────────────────
//
// 1. AddSimformAuditingForAspNetCore registers the pipeline plus the default ASP.NET Core
//    providers (HttpContext-claims-based user, header/trace-based correlation id).
builder.Services.AddSimformAuditingForAspNetCore(
    configureAuditing: options =>
    {
        options.SourceName = "Simform.Data.Auditing.ExternalDemo.Api";

        // Common secret names (Password, Token, ApiKey, ...) are masked by default (see the
        // package's SENSITIVE-DATA.md). Salary is not a secret name, so Employee.Salary is masked
        // explicitly via IsAuditMasked() in HrDbContext.OnModelCreating.
    },
    configureAspNetCore: options => options.CorrelationHeader = "X-Correlation-ID");

// 2. Override the default user provider with a development/test one, so this demo can simulate
//    different users via a header instead of standing up real authentication. Registered last, so
//    it wins over the HttpContextCurrentUserProvider the line above already registered — see
//    Providers/DevelopmentCurrentUserProvider.cs for why this is explicitly NOT for production use.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserProvider, DevelopmentCurrentUserProvider>();

// 3. Attach the interceptors. The (sp, options) overload keeps the interceptor scoped, so the
//    scoped user provider above is resolved per request rather than captured once.
builder.Services.AddDbContext<HrDbContext>((sp, options) => options
    .UseSqlServer(builder.Configuration.GetConnectionString("Hr"))
    .AddSimformAuditing(sp));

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
