# Current user and correlation id

How `Simform.Data.Auditing` learns who made a change and how to group the audit records one logical
operation produces, without knowing anything about how that operation authenticates or where it runs.

---

## 1. The two abstractions

```csharp
public interface ICurrentUserProvider
{
    AuditUser? GetCurrentUser();
}

public interface ICorrelationIdProvider
{
    string GetCorrelationId();
}
```

Both are resolved from DI **once per `SaveChanges`**, by the scoped
`AuditSaveChangesInterceptor` (see [ARCHITECTURE.md §7.4](ARCHITECTURE.md)). Neither interface
mentions HTTP, claims, a specific identity provider, or even the word "authentication" — the
auditing pipeline itself has no opinion on any of that. `AddDataAuditing(...)` — the
registration used by a non-web host — depends only on `ICurrentUserProvider`, an interface with no
knowledge of `HttpContext`; nothing about the interceptor's own logic changes based on where the
implementation it's given comes from.

This was previously also an assembly-level guarantee: through `1.0.0`, `Simform.Data.Auditing`
referenced only `Microsoft.EntityFrameworkCore` and the `Microsoft.Extensions.*` abstractions, with
no `Microsoft.AspNetCore.*` package to reference at all, so `HttpContext` could not appear in the
core even by accident. At `2.0.0` the ASP.NET Core integration merged into this same package (see
`IMPLEMENTATION-NOTES.md` §12), so that specific compiler-enforced guarantee no longer holds —
`HttpContextCurrentUserProvider` now lives in the same assembly as `AuditSaveChangesInterceptor`.
The interface boundary above is what still keeps the interceptor itself host-agnostic; it is a
design discipline now, not something the compiler enforces on its own.

### Why both are synchronous

This is the detail most implementations get wrong. Both methods run on the `SaveChanges` hot path,
inside the interceptor, with a transaction already open. An `async` signature invites an
implementation that calls a user service, queries a database, or makes an HTTP call from inside that
interceptor — which is simultaneously an N+1 query pattern and a re-entrancy hazard (§6 of
[ARCHITECTURE.md](ARCHITECTURE.md) covers why re-entrancy specifically is dangerous here).

The contract is deliberately narrow: **cheap, synchronous, no I/O.** A host that genuinely needs
asynchronous resolution — a call to a remote identity service, say — does it once at the request or
message boundary, before `SaveChanges` ever runs, and stashes the result somewhere synchronous
reads can find it. That is exactly what `HttpContext.User` already is for ASP.NET Core, and exactly
what `AuditContext` (§4) provides for everything else.

### What `ICurrentUserProvider` returns

```csharp
public readonly record struct AuditUser(string UserId, string? UserName = null, string? TenantId = null);
```

`GetCurrentUser()` returns `AuditUser?` — nullable at the outer level, because **the absence of a
user is a first-class, expected answer**, not an error. Returning `null` is correct for:

- an unauthenticated request,
- a migration, seed script or scheduled job with no human behind it,
- any context the provider genuinely cannot resolve.

The package never invents a placeholder principal. An audit record with `UserId = "anonymous"` is
indistinguishable from one written by a real user literally named `anonymous`; an audit record with
`UserId = NULL` says, truthfully, "no user was resolved for this change." See §5 for exactly what
this means for an unauthenticated HTTP request.

---

## 2. Provider-independence: how it is actually enforced

The requirement was "must not assume JWT, Identity, Entra ID, or any particular authentication
mechanism." Three things make that true rather than aspirational:

1. **`ICurrentUserProvider.GetCurrentUser()` takes no parameters and knows nothing about claims,
   tokens, or headers.** It returns a `UserId` string. What that string *is* — a `sub` claim, an
   Entra object id, a Windows SID, a service-account name — is entirely up to the implementation.
2. **The default ASP.NET Core implementation reads a *configurable list* of claim types**, not one
   hard-coded claim name (§3). The same implementation works whether the token came from an OpenID
   Connect provider, Entra ID, a custom JWT issuer, or ASP.NET Core Identity's cookie claims.
3. **`ICurrentUserProvider` itself — the interface `AddDataAuditing` actually depends on — still
   knows nothing about `ClaimsPrincipal`.** Through `1.0.0` this was also a hard assembly boundary:
   the core package couldn't reference `ClaimsPrincipal` even if it wanted to, because that type
   lived in a separate `Simform.Data.Auditing.AspNetCore` package it didn't reference. That package
   was merged into this one at `2.0.0` (see `IMPLEMENTATION-NOTES.md` §12), so the assembly boundary
   is gone — but the *interface* boundary that actually matters here is untouched:
   `HttpContextCurrentUserProvider` is one implementation of `ICurrentUserProvider` among several
   (see §4), not something the core auditing pipeline is coupled to.

---

## 3. The ASP.NET Core implementations

### `HttpContextCurrentUserProvider`

```csharp
public sealed class HttpContextCurrentUserProvider(
    IHttpContextAccessor httpContextAccessor,
    IOptions<AspNetCoreAuditOptions> options) : ICurrentUserProvider
{
    public AuditUser? GetCurrentUser()
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity is not { IsAuthenticated: true }) return null;

        var userId = FindFirst(principal, _options.UserIdClaimTypes);
        if (string.IsNullOrEmpty(userId)) return null;

        return new AuditUser(userId,
            FindFirst(principal, _options.UserNameClaimTypes),
            FindFirst(principal, _options.TenantClaimTypes));
    }
}
```

### The claim name is configurable — as a fallback *chain*, not just a single name

`AspNetCoreAuditOptions` exposes three ordered lists, tried first-match-wins:

```csharp
public IList<string> UserIdClaimTypes { get; } = ["sub", ClaimTypes.NameIdentifier];
public IList<string> UserNameClaimTypes { get; } = ["preferred_username", "name", ClaimTypes.Name, ClaimTypes.Email];
public IList<string> TenantClaimTypes { get; } = ["tid", "tenant_id", "tenantId"];
```

This does more than the spec's literal ask ("make the claim name configurable") because a single
configurable name is not quite enough in practice: `sub` is the raw claim on an unmapped JWT
principal, but ASP.NET Core's default claim-type mapping rewrites it to
`ClaimTypes.NameIdentifier` before your code ever sees it. A single fixed name would work against one
of those but not the other. The list handles both, and the same mechanism lets Entra ID's `oid`
claim work with no code change:

```csharp
builder.Services.AddDataAuditingForAspNetCore(configureAspNetCore: o =>
{
    o.UserIdClaimTypes.Clear();
    o.UserIdClaimTypes.Add("oid");   // Entra ID's object id, not a name this package hard-codes
});
```

### `HttpContextCorrelationIdProvider`

Resolution order, first hit wins:

1. The value `CorrelationIdMiddleware` already resolved for this request (`HttpContext.Items`).
2. The inbound `X-Correlation-ID` header (name configurable), **validated** — length and character
   checked, because it is attacker-controlled and would otherwise flow unchecked into logs and into
   an indexed database column. **Only when `TrustInboundCorrelationHeader` is `true`; the default
   is `false`**, because a well-formed value is still caller-chosen and can reuse another request's
   id. Enable it only behind a gateway that sets the header and strips it from client requests.
3. `Activity.Current`'s W3C trace id, which is what makes an audit record pivotable into a
   distributed trace. **A trace continued from an inbound `traceparent` is used only when
   `TrustInboundTraceParent` is `true`; the default is `false`**, because that trace id is chosen by
   the caller exactly like the header. Otherwise a version 7 GUID is generated for that request; the
   trace id is still recorded in the `TraceId` column.
4. `HttpContext.TraceIdentifier`.
5. A freshly generated version 7 GUID.

`CorrelationIdMiddleware` runs this chain once per request, stashes the result, and echoes it on the
response header — so every provider call within that request, and every audit record any of them
attribute, agrees on one value. Register it early:

```csharp
app.UseCorrelationId();   // before authentication, before endpoints — so even a failed
                          // or unauthenticated request is correlated
```

---

## 4. Background jobs, console applications and automated tests

ASP.NET Core has a natural per-request scope to hang `HttpContext` off. A worker processing a queue,
or a console tool running one operation, does not — so the core ships an `AsyncLocal`-backed ambient
context for exactly that case, entirely inside the provider-independent core (no ASP.NET Core
dependency required):

```csharp
public static class AuditContext
{
    public static AuditUser? CurrentUser { get; }
    public static string? CurrentCorrelationId { get; }

    public static void SetUser(AuditUser? user);
    public static void SetCorrelationId(string? correlationId);

    // Sets both, restores whatever was set before, on Dispose — the idiomatic entry point.
    public static IDisposable BeginScope(AuditUser? user, string? correlationId = null);
}
```

`AsyncLocal<T>` is what makes this safe for concurrent work: the value flows with one async call
chain and is invisible to a sibling chain processing a different message at the same time — proven
in `AuditContextTests.Concurrent_flows_do_not_see_each_others_scope`.

### Background jobs / message consumers

```csharp
services.AddDataAuditing(...).WithCurrentUser<AmbientCurrentUserProvider>();
// ICorrelationIdProvider left as the default ActivityCorrelationIdProvider — it already checks
// AuditContext.CurrentCorrelationId before falling back to Activity.Current or generating one.
```

```csharp
await foreach (var message in consumer.ReadAllAsync(stoppingToken))
{
    using (AuditContext.BeginScope(new AuditUser($"worker:{message.QueueName}"), message.MessageId))
    {
        await handler.HandleAsync(message, stoppingToken);   // any SaveChanges in here is attributed
    }
}   // scope restored — the next message starts clean, even if this one is still finishing on another thread
```

Every audit record produced while handling one message shares that message's id as its correlation
id, and every message is isolated from every other message being handled concurrently.

### Console applications

The same mechanism, for a program with no message loop at all:

```csharp
var services = new ServiceCollection();
services.AddDataAuditing(o => o.SourceName = "MyApp.MigrationTool")
        .WithCurrentUser<StaticCurrentUserProvider>();   // one fixed principal for the whole run
services.AddSingleton(new AuditUser("system:migration-tool"));
```

or, for a one-off scope inside a larger console tool:

```csharp
using (AuditContext.BeginScope(new AuditUser($"console:{Environment.UserName}")))
{
    await RunImportAsync(args, ct);
}
```

`StaticCurrentUserProvider` and `NullCurrentUserProvider` (the default, returning `null`
unconditionally) cover the cases where there is no notion of "current" work at all — a scheduled job
that always runs as the same service account, or a tool where "no attribution" is the honest answer.

### Automated tests

The whole point of keeping the interfaces this narrow is that a test provider is trivial to write and
needs no ASP.NET Core test host:

```csharp
services.AddSingleton<ICurrentUserProvider>(new StaticCurrentUserProvider(new AuditUser("test-user")));
services.AddSingleton<ICorrelationIdProvider>(new FixedCorrelationIdProvider("test-correlation"));
```

This is exactly the pattern `AuditingTestHost` uses throughout this repository's own test suite
([tests/.../Fixtures/AuditingTestHost.cs](../tests/Simform.Data.Auditing.Tests/Fixtures/AuditingTestHost.cs)):
deterministic user and correlation id, injected like any other service, with no HTTP pipeline
anywhere in the picture.

---

## 5. A full ASP.NET Core worked example

```csharp
// Program.cs
using Simform.Data.Auditing;

var builder = WebApplication.CreateBuilder(args);

// ── Current user provider + correlation id provider + audit options, together ──────────────────
builder.Services.AddDataAuditingForAspNetCore(
    configureAuditing: o =>
    {
        o.SourceName = "MyApp.Api";
        o.FailureMode = AuditFailureMode.FailClosed;          // default; see ARCHITECTURE.md §13
        o.SensitivePropertyNames.Add("NationalId");            // on top of the default list
    },
    configureAspNetCore: o =>
    {
        o.CorrelationHeader = "X-Correlation-ID";              // default; shown for clarity
        o.EchoCorrelationHeader = true;
        o.TrustInboundCorrelationHeader = false;                // default; true only behind a gateway that sets the header
        o.TrustInboundTraceParent = false;                      // default; true only behind a gateway that controls traceparent

        // The claim name configuration the spec asks for. Defaults already handle "sub" (raw JWT)
        // and its NameIdentifier-mapped form; this is what changing it for a different identity
        // provider — Entra ID, here — looks like.
        o.UserIdClaimTypes.Clear();
        o.UserIdClaimTypes.Add("oid");
        o.TenantClaimTypes.Clear();
        o.TenantClaimTypes.Add("tid");
    });

// AddDataAuditingForAspNetCore already registered HttpContextCurrentUserProvider and
// HttpContextCorrelationIdProvider as ICurrentUserProvider / ICorrelationIdProvider. Nothing further
// is needed unless a provider is being overridden (see §4 for the worker/console equivalents).

builder.Services.AddDbContext<AppDbContext>((sp, options) => options
    .UseSqlServer(builder.Configuration.GetConnectionString("Default"))
    .AddDataAuditing(sp));   // scoped — see ARCHITECTURE.md §7.4 for why this overload matters

builder.Services.AddAuthentication(/* your scheme */);
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseCorrelationId();        // before authentication: even a 401 gets correlated
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
await app.RunAsync();
```

```csharp
// AppDbContext.cs — the only auditing-aware line is the last one
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<User>().Property(u => u.PasswordHash).IsAuditMasked();
    modelBuilder.ApplyAuditingConfiguration(configure: audit => audit.ToTable("AuditEntries", "dbo"));
}
```

That is the complete configuration surface: one call registers both providers and the correlation
middleware wiring, `AddDataAuditing(sp)` attaches the interceptors, and `ApplyAuditingConfiguration`
maps the table. No controller or service anywhere in the application references auditing at all.

The demo API in this repository (
[Demo/Simform.Data.Auditing.ExternalDemo.Api/Program.cs](../Demo/Simform.Data.Auditing.ExternalDemo.Api/Program.cs))
runs exactly this shape end to end against SQL Server.

---

## 6. What happens when the request is unauthenticated

This is worth spelling out precisely, because it is the behaviour most likely to surprise someone
reading an audit table for the first time.

1. `HttpContextCurrentUserProvider.GetCurrentUser()` checks `HttpContext.User.Identity.IsAuthenticated`.
   An anonymous request — no credentials sent, or an `[AllowAnonymous]` endpoint — fails that check
   immediately and the method returns `null`.
2. The interceptor stores `null` on the batch. Every `AuditEntry` produced by that `SaveChanges`
   gets `UserId = NULL`, `UserName = NULL`, `TenantId = NULL`.
3. **Nothing else about the record is affected.** The entity type, the entity id, the old/new value
   snapshots, the timestamp and the correlation id are all captured exactly as they would be for an
   authenticated change. Only attribution is missing.
4. The correlation id is still resolved and still shared across every record in the batch — an
   unauthenticated write is still traceable to *which request* made it, even though *who* is unknown.
   `CorrelationIdMiddleware` runs before authentication in the pipeline specifically so this holds
   even when the request never reaches an authenticated state at all.
5. If the endpoint requires authorization, the framework rejects the request with `401`/`403` before
   any handler — and therefore before any `SaveChanges` — runs. The scenario above is specifically
   for an endpoint that permits anonymous access but still writes to an audited entity: seed data
   endpoints, public sign-up flows, health-check writes, and similar.

The alternative — writing `"anonymous"` or `"system"` into `UserId` — was rejected deliberately (see
§1 above and [ARCHITECTURE.md, design question 14](ARCHITECTURE.md#q14-how-should-current-user-information-be-resolved)).
A `NULL` is queryable (`WHERE UserId IS NULL`) and unambiguous. A string is neither: it collides with
any real user who happens to share it, and it invites exactly the two-values-mean-the-same-thing bugs
that audit tables exist to prevent everywhere else in the schema.

---

## 7. Test coverage

Every provider described above has direct unit test coverage, none of which existed before this
pass:

| Area | File |
|---|---|
| `AuditContext` — ambient scope, nesting, async-flow, concurrent isolation | [`tests/.../Identity/AuditContextTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/AuditContextTests.cs) |
| `ActivityCorrelationIdProvider` — trace id pickup, ambient override, generation | [`ActivityCorrelationIdProviderTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/ActivityCorrelationIdProviderTests.cs) |
| `HttpContextCurrentUserProvider` — claims resolution, **unauthenticated → null**, claim configurability | [`HttpContextCurrentUserProviderTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/HttpContextCurrentUserProviderTests.cs) |
| `HttpContextCorrelationIdProvider` — header validation, fallback chain, middleware stash | [`HttpContextCorrelationIdProviderTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/HttpContextCorrelationIdProviderTests.cs) |
| `CorrelationIdMiddleware` — stashing, echoing, surviving a downstream throw | [`CorrelationIdMiddlewareTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/CorrelationIdMiddlewareTests.cs) |
| DI registration — defaults, `WithCurrentUser<T>`/`WithCorrelationId<T>` overrides, configuration binding | [`RegistrationTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/RegistrationTests.cs) |
| Pooling and context factories — shared interceptor verified, ambient providers attribute every scope, scope-bound providers refused | [`SharedOptionsTests.cs`](../tests/Simform.Data.Auditing.Tests/Identity/SharedOptionsTests.cs) |

## 8. DbContext pooling and factories

`AddDbContext` builds a context's options per scope, so `AddDataAuditing(sp)` receives the request
scope and the interceptor — with the user provider it holds — is per request. That is the
recommended registration.

Four registrations build the options **once** and reuse them for every context instead:

- `AddDbContextPool`
- `AddPooledDbContextFactory`
- `AddDbContextFactory` with its default singleton lifetime (common in Blazor Server)
- any context resolved from the root provider, outside a scope

There, `AddDataAuditing(sp)` receives the root provider, and one interceptor serves every request.
That is only correct when every provider it holds reads its answer **at call time** from ambient
state — `IHttpContextAccessor`, `AuditContext`/`AsyncLocal`, `Activity.Current` — rather than
remembering something from the scope that created it. A provider that injects a scoped "current
request" service would attribute every change, from every request, to that one scope's user.

So `AddDataAuditing(sp)` checks, when the options are built and before any save:

- It recognises the root provider and resolves the shared interceptor from one dedicated,
  long-lived scope, so ASP.NET Core's scope validation (on in Development) does not fail.
- It requires every `ICurrentUserProvider`, `ICorrelationIdProvider`, `IAuditMetadataEnricher`,
  `IAuditSink` and `IAuditFailureHandler` the interceptor holds to be marked
  `[AuditScopeIndependent]`. All of the package's own are. Anything else throws
  `AuditingConfigurationException`, naming the offending types, in every environment.

A pooled context's save also re-checks this (cheaply, once), as a backstop for DI containers where
the root provider cannot be recognised.

Your options when the check fails:

1. Register the context with `AddDbContext`, or the factory with
   `AddDbContextFactory<T>(..., ServiceLifetime.Scoped)`, so the options — and the interceptor — are
   per scope again. Nothing else changes.
2. Make the provider read ambient state at call time, then mark it:

   ```csharp
   [AuditScopeIndependent]
   public sealed class TenantUserProvider(IHttpContextAccessor http) : ICurrentUserProvider
   {
       public AuditUser? GetCurrentUser() => /* read http.HttpContext now, never cache it */;
   }
   ```

   The attribute disables the safety check for that type, so apply it only when it is true.

