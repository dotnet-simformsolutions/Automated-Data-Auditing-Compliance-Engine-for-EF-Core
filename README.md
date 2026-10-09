# Simform.Data.Auditing

Automatic EF Core 10 auditing as a reusable NuGet package. Register it once; application developers
write no audit code in controllers or services.

Every `Added`, `Modified` and `Deleted` entity that passes through `SaveChanges`/`SaveChangesAsync`
produces an immutable `AuditEntry` carrying the user, timestamp, entity type, entity key, action,
old/new value JSON and a correlation id.

Repository: <https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core>

---

## Using this package in your own solution

### 1. Install

```bash
dotnet add package Simform.Data.Auditing
```

```xml
<PackageReference Include="Simform.Data.Auditing" Version="2.0.0" />
```

One NuGet dependency (`Microsoft.EntityFrameworkCore`) plus a `FrameworkReference` to
`Microsoft.AspNetCore.App`. The framework reference adds no extra packages to a web app that already
targets `Microsoft.NET.Sdk.Web` — see "Non-web hosts" below if yours doesn't.

<p align="center">
  <img src="docs/images/nuget-package-manager.png" alt="Visual Studio's NuGet Package Manager showing Simform.Data.Auditing, version 2.0.0, installed into the external demo project" width="760">
</p>
<p align="center"><em>Simform.Data.Auditing on nuget.org, installed like any other package — no special access to this repository required.</em></p>

### 2. Register the pipeline

```csharp
builder.Services.AddSimformAuditingForAspNetCore(
    configureAuditing: o => o.SourceName = "MyApp",
    configureAspNetCore: o => o.CorrelationHeader = "X-Correlation-ID");
```

### 3. Attach the interceptor to your `DbContext`

```csharp
builder.Services.AddDbContext<AppDbContext>((sp, options) => options
    .UseSqlServer(connectionString)
    .AddSimformAuditing(sp));   // the (sp, options) overload keeps the interceptor SCOPED
```

Use the `(sp, options)` overload, not a version that doesn't take `sp`. A singleton-captured
interceptor would resolve `ICurrentUserProvider` once for the whole process and attribute every
subsequent audit row to whichever user happened to make the first request.

### 4. Wire request correlation

```csharp
var app = builder.Build();
app.UseCorrelationId();   // before authentication — even a failed/anonymous request stays correlated
```

### 5. Map the audit table, and say what must not be captured

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<User>().Property(u => u.PasswordHash).IsAuditMasked();
    modelBuilder.Entity<SessionPing>().IsAuditIgnored();

    modelBuilder.ApplyAuditingConfiguration(configure: audit =>
    {
        audit.ToTable("AuditEntries", "dbo");
        audit.Property(a => a.OldValues).HasColumnType("nvarchar(max)");
        audit.Property(a => a.NewValues).HasColumnType("nvarchar(max)");
    });
}
```

`configure` is where provider-specific mapping belongs — table/schema name, column types, native
`json` columns. The package itself depends only on `Microsoft.EntityFrameworkCore` (no
`.Relational`), so it can't make those calls for you; that's also what keeps it usable with any
provider.

### 6. Add and apply a migration

`AuditEntry` becomes an ordinary mapped entity once step 5 runs, so it needs a migration like
anything else in your model:

```bash
dotnet ef migrations add AddAuditEntries
dotnet ef database update
```

Skip this and the rest of the pipeline still wires up fine — you'll only find out at runtime, the
first time a `SaveChangesAsync` call tries to insert into a table that doesn't exist yet
(fail-closed by default: see Configuration below — that failure rolls the business write back too).

That is the entire integration. Controllers and services keep calling `SaveChangesAsync` and know
nothing about auditing.

## Reading the audit trail

`AuditEntry` is a normal entity in your model after step 5, so it's queried like anything else.
Exposing a `DbSet` on your context is optional but convenient:

```csharp
public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
```

```csharp
// Everything that happened to one entity, most recent first
var history = await db.AuditEntries
    .Where(a => a.EntityType.EndsWith(nameof(Employee)) && a.EntityId == employeeId.ToString())
    .OrderByDescending(a => a.TimestampUtc)
    .ToListAsync();

// Every record produced by one logical request/operation
var oneRequest = await db.AuditEntries
    .Where(a => a.CorrelationId == correlationId)
    .ToListAsync();
```

`OldValues`, `NewValues`, `ChangedColumns`, `EntityKeyJson` and `MetadataJson` are stored as JSON
strings — deserialize them with your own DTOs, or read them as-is for display/export.

<p align="center">
  <img src="docs/images/audit-table-masked-salary.png" alt="A SQL query against dbo.AuditEntries. Row 9 is a Modified entry whose NewValues and ChangedColumns both read Salary, highlighted in red, with the value itself replaced by three asterisks rather than the real figure." width="900">
</p>
<p align="center"><em>A real query against <code>dbo.AuditEntries</code> after an Employee's salary was updated.
<code>ChangedColumns</code> still names <code>Salary</code> as one of the properties that changed (highlighted,
right), but <code>NewValues</code> carries <code>"***"</code> instead of the real number (highlighted, left) —
masked, not omitted, exactly as
<a href="https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/SENSITIVE-DATA.md">docs/SENSITIVE-DATA.md</a> describes.</em></p>

## What it handles

| | |
|---|---|
| **States** | `Added` (old = null), `Modified` (both, changed properties only by default), `Deleted` (new = null) |
| **Keys** | Single, **composite**, shadow and store-generated — resolved from EF metadata, no marker interface |
| **Shadow properties** | Captured by default; they carry the foreign keys and timestamps that explain a change |
| **Owned types** | Folded into the owner's snapshot — including when the owner itself is `Unchanged` |
| **Sensitive data** | Model configuration or attributes (per-property, on by default) plus an opt-in name convention (never on by default — see below); masked, not omitted, unless told otherwise |
| **Exclusion** | `[AuditIgnore]`, `IsAuditIgnored()`, or `IgnoredEntities` / `IgnoredProperties` in configuration |
| **JSON** | Naming policy, indentation, and serializer options for custom value types |
| **Transactions** | The interceptor opens one when the caller has not, so the audit write is atomic with the change |
| **Failure** | Fail-closed by default; fail-open requires a failure handler |
| **Identity** | `ICurrentUserProvider` / `ICorrelationIdProvider` — sync, no I/O, no auth-mechanism assumed. HTTP, background jobs, console apps and tests all covered ([docs/IDENTITY.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IDENTITY.md)) |
| **Providers** | Any — the package's only NuGet dependency is `Microsoft.EntityFrameworkCore`. It does carry a `FrameworkReference` to `Microsoft.AspNetCore.App` for the built-in ASP.NET Core integration (see below) |
| **Storage** | One `dbo.AuditEntries` table, UTC-guaranteed timestamps, four purpose-built indexes, four layers of immutability |

## ASP.NET Core integration, included

`ICurrentUserProvider` and `ICorrelationIdProvider` are the two extension points the auditing
pipeline needs and can't answer generically. This package supplies `HttpContext`-backed
implementations of both, in the `Simform.Data.Auditing.AspNetCore` namespace:

- `ICurrentUserProvider`, backed by `HttpContext.User` — reads a configurable, ordered list of
  claim types (defaults handle both a raw JWT's `sub` and ASP.NET Core's claim-mapped
  `NameIdentifier`). Returns no user for an unauthenticated request rather than inventing one.
- `ICorrelationIdProvider`, backed by an inbound/outbound correlation header
  (`X-Correlation-ID` by default), falling back to `Activity.Current`'s W3C trace id and then to a
  generated id. `CorrelationIdMiddleware` resolves it once per request and echoes it on the
  response.

Steps 2 and 4 above (`AddSimformAuditingForAspNetCore(...)` and `app.UseCorrelationId()`) wire both
in.

### Non-web hosts

For a console tool, a Worker Service, or a background job, use `AddSimformAuditing(...)` in place of
step 2's `...ForAspNetCore` call, and supply your own `ICurrentUserProvider` — or use
`AuditContext.BeginScope(...)` with the built-in `AmbientCurrentUserProvider`, an `AsyncLocal`-backed
option shipped for exactly this case, so a background job can attribute a batch of changes to the
user or process that queued it.

A non-web host that never calls `AddSimformAuditingForAspNetCore` still resolves the ASP.NET Core
shared framework at restore time (the `FrameworkReference` is unconditional in this package), but
only the core auditing pipeline actually runs — the `Microsoft.EntityFrameworkCore` dependency is
the only package weight it adds.

## Known limitation: set-based operations

**`ExecuteUpdate`, `ExecuteDelete` and raw SQL cannot be audited by a `SaveChangesInterceptor`.**
They never touch the change tracker and never call `SaveChanges`. This is inherent to the EF Core
interceptor contract, not a gap in this package, and it is stated here rather than buried because a
package that implies complete coverage and silently misses these is worse than one that draws the
line.

Use the audited wrappers instead:

```csharp
// Injected: AuditedBulkOperations
await bulk.ExecuteDeleteAsync(db.Orders.Where(o => o.IsStale), db, ct);
await bulk.ExecuteUpdateAsync(db.Products.Where(p => p.Price < 20), db,
    setters => setters.SetProperty(p => p.IsActive, false), ct);
```

They read the affected rows first, which costs an extra query. That is the honest price of auditing
a set-based operation.

## Configuration

Bind from `appsettings.json` (`services.AddSimformAuditing(configuration.GetSection("Auditing"))`)
or configure in code:

```csharp
builder.Services.AddSimformAuditingForAspNetCore(o =>
{
    o.Enabled = true;
    o.FailureMode = AuditFailureMode.FailClosed;   // default
    o.CaptureMode = AuditCaptureMode.OptOut;       // default; OptIn audits nothing unmarked

    // Configuration-based exclusion, alongside [AuditIgnore] and IsAuditIgnored()
    o.IgnoredEntities  = ["SessionPing", "MyApp.Data.OutboxMessage"];
    o.IgnoredProperties = ["CreatedBy", "UserAccount.InternalNotes"];  // bare or entity-qualified

    // Name-based masking is OFF until you turn it on — the package never masks a property just
    // because of what it's called. One call adds a curated preset (Password, PasswordHash,
    // RefreshToken, AccessToken, Secret, ApiKey and related names); add your own on top of it.
    o.UseCommonSensitivePropertyNames();
    o.SensitivePropertyNames.Add("NationalId");
    o.SensitiveBehavior = SensitiveValueBehavior.Mask;   // default: masked, not dropped

    o.Json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.Json.WriteIndented = false;
});
```

`IgnoredProperties` drops a property entirely; `SensitivePropertyNames` keeps it and masks the
value. Prefer masking for secrets — omitting makes a changed password indistinguishable from an
unchanged one. Full guide, including the two places redaction deliberately does not reach and the
security implications of what an audit snapshot contains, in
[docs/SENSITIVE-DATA.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/SENSITIVE-DATA.md).

Quick option reference:

| Option | Default | What it does |
|---|---|---|
| `Enabled` | `true` | Kill switch — `false` makes the interceptor a no-op. |
| `FailureMode` | `FailClosed` | `FailClosed` rolls back the business write if the audit write fails; `FailOpen` commits anyway and hands the failed records to a registered `IAuditFailureHandler`. |
| `CaptureMode` | `OptOut` | `OptOut` audits everything except what's excluded; `OptIn` audits nothing unless explicitly marked. |
| `ModifiedValues` | `ChangedOnly` | `ChangedOnly` captures only properties EF reports as modified; `AllProperties` captures the whole row regardless. |
| `OwnedEntities` | `NestInOwner` | Folds an owned type's change into the owner's snapshot, including when the owner itself is `Unchanged`. |
| `SensitiveBehavior` | `Mask` | `Mask` keeps the property with its value replaced by `MaskText` (`"***"`); `Omit` drops the property entirely. |

---

## About this repository

The rest of this document is for people working *on* this package — cloning the repo, running the
test suite, packing and publishing a new version — rather than just consuming it.

### Solution layout

| Path | Purpose | Packable |
|---|---|---|
| [nuget/Simform.Data.Auditing/](https://github.com/dharvi-simform/Simform.Data.Auditing/tree/master/nuget/Simform.Data.Auditing) | The whole package. Core auditing (EF Core + one `PackageReference`, no provider package, no `.Relational`) plus built-in ASP.NET Core integration under the `Simform.Data.Auditing.AspNetCore` namespace, via `FrameworkReference` so it adds no extra NuGet dependencies. Was two packages through `1.0.0`; merged into one at `2.0.0` — see [docs/IMPLEMENTATION-NOTES.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IMPLEMENTATION-NOTES.md) §12 for the trade-off. | yes |
| [Demo/Simform.Data.Auditing.ExternalDemo.Api/](https://github.com/dharvi-simform/Simform.Data.Auditing/tree/master/Demo/Simform.Data.Auditing.ExternalDemo.Api) | A **separate solution**, consuming the package as an ordinary NuGet `PackageReference` from a local feed — proves the packed `.nupkg` is actually installable. Department/Employee HR API, MVC controllers, Swagger. | no |
| [tests/Simform.Data.Auditing.Tests/](https://github.com/dharvi-simform/Simform.Data.Auditing/tree/master/tests/Simform.Data.Auditing.Tests) | 122 tests: 109 behavioural on SQLite in-memory (proves the core has no SQL Server coupling) + 13 integration tests re-run against real SQL Server. | no |

`samples/Simform.Data.Auditing.Demo.Api/` — the in-repo, `ProjectReference`-based demo that exercised
each hard case individually (composite keys, owned types, sensitive properties, bulk operations) —
was removed once the same cases were fully covered by asserted tests instead of a manually-run one;
see [docs/IMPLEMENTATION-NOTES.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IMPLEMENTATION-NOTES.md) for the record.

### Commands

```bash
dotnet build                         # 0 warnings, 0 errors
dotnet test                          # 122 passing (the SQL Server tier skips cleanly if no server is reachable)
dotnet pack -c Release -o artifacts  # Simform.Data.Auditing.2.0.0.nupkg/.snupkg

# External-consumer demo — a separate solution; see Demo/.../README.md
dotnet pack -c Release -o artifacts               # produces the packages the demo restores
cd Demo && dotnet tool restore && dotnet restore
dotnet dotnet-ef database update --project Simform.Data.Auditing.ExternalDemo.Api
dotnet run --project Simform.Data.Auditing.ExternalDemo.Api
```

The demo auto-applies migrations in Development and exposes OpenAPI at `/openapi/v1.json`. It has no
identity provider, so send `X-Demo-User` (and optionally `X-Demo-Tenant`) to give the real
`HttpContextCurrentUserProvider` a `ClaimsPrincipal` to read.

### Build conventions

- **.NET 10**, **EF Core 10.0.12**. `global.json` pins the SDK.
- **Central Package Management** — every version lives in [Directory.Packages.props](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/Directory.Packages.props).
- **`TreatWarningsAsErrors`**, `latest-recommended` analysers, and NuGet vulnerability auditing on
  every project. This caught two vulnerable transitive packages before a line of code existed.
- [nuget.config](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/nuget.config) clears machine-wide feeds and uses nuget.org only.

### Design and further reading

- [docs/ARCHITECTURE.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/ARCHITECTURE.md) — the full design: structure, classes, data flow,
  audit schema, dependency flow, EF Core interceptor considerations, eighteen design questions,
  risks, package structure, POC vs production scope.
- [docs/PERSISTENCE.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/PERSISTENCE.md) — the storage model column by column, how entries are
  persisted, how transactions are handled, what happens when the audit write fails, and the
  immutability and indexing strategy.
- [docs/IDENTITY.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IDENTITY.md) — `ICurrentUserProvider` / `ICorrelationIdProvider`, a full
  ASP.NET Core worked example, patterns for background jobs / console apps / tests, and exactly what
  happens on an unauthenticated request.
- [docs/SENSITIVE-DATA.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/SENSITIVE-DATA.md) — both exclusion mechanisms, why name-based
  masking is opt-in rather than automatic, the two places redaction does not reach, and the security
  implications of what an audit snapshot contains.
- [docs/PACKAGING.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/PACKAGING.md) — package metadata, exact commands for build/test/pack/local
  feed/install/update/inspect, and the full end-to-end verification against `Demo/` on the
  packed `2.0.0` build.
- [docs/PUBLISHING.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/PUBLISHING.md) — the ten-point pre-publish checklist with results, and
  how `Demo/` moves from the local feed to the published package. **Published**:
  [`Simform.Data.Auditing`](https://www.nuget.org/packages/Simform.Data.Auditing) `0.1.0`, `1.0.0`
  and `2.0.0` are all live on nuget.org, via
  [`.github/workflows/publish.yml`](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/.github/workflows/publish.yml) (NuGet Trusted Publishing — no
  API key stored anywhere).
  [`Simform.Data.Auditing.AspNetCore`](https://www.nuget.org/packages/Simform.Data.Auditing.AspNetCore)
  was published alongside them through `1.0.0`, then merged into the core package at `2.0.0` — see
  [docs/IMPLEMENTATION-NOTES.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IMPLEMENTATION-NOTES.md) §12.
- [docs/sql/audit-immutability.sql](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/sql/audit-immutability.sql) — the database-level
  append-only grants, which are the only layer that stops a compromised application.
- [docs/IMPLEMENTATION-NOTES.md](https://github.com/dharvi-simform/Simform.Data.Auditing/blob/master/docs/IMPLEMENTATION-NOTES.md) — where the built code deviates from
  the proposal, why, and the SQL Server verification results.

Three things worth knowing before reading the code:

1. **Capture is two-phase.** Original values are read in `SavingChangesAsync`; current values and
   store-generated keys only exist in `SavedChangesAsync`. A single-phase design records
   `EntityId = 0` for every inserted row.
2. **`SavedChanges` fires after EF's implicit commit**, so the interceptor opens the transaction
   itself when the caller has none — otherwise the audit write is not actually atomic with the
   business write, however much it looks like it.
3. **Register the interceptor scoped.** A singleton captures the first request's user provider and
   attributes every subsequent change to that user. The `AddSimformAuditing(sp)` overload exists to
   make the correct wiring the easy one.
