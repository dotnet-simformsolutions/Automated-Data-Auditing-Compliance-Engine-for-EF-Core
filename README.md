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
<PackageReference Include="Simform.Data.Auditing" Version="4.0.0" />
```

One NuGet dependency (`Microsoft.EntityFrameworkCore`, `[10.0.12, 11.0.0)`) plus a `FrameworkReference` to
`Microsoft.AspNetCore.App`. The framework reference adds no extra packages to a web app that already
targets `Microsoft.NET.Sdk.Web` — see "Non-web hosts" below if yours doesn't.

### 2. Register the pipeline

```csharp
builder.Services.AddDataAuditingForAspNetCore(
    configureAuditing: o => o.SourceName = "MyApp",
    configureAspNetCore: o => o.CorrelationHeader = "X-Correlation-ID");
```

### 3. Attach the interceptor to your `DbContext`

```csharp
builder.Services.AddDbContext<AppDbContext>((sp, options) => options
    .UseSqlServer(connectionString)
    .AddDataAuditing(sp));   // the (sp, options) overload keeps the interceptor SCOPED
```

Use the `(sp, options)` overload, not a version that doesn't take `sp`. A singleton-captured
interceptor would resolve `ICurrentUserProvider` once for the whole process and attribute every
subsequent audit row to whichever user happened to make the first request.

**Add your own `SaveChanges` interceptors before `AddDataAuditing(sp)`**, so the auditing interceptor
runs last:

```csharp
builder.Services.AddDbContext<AppDbContext>((sp, options) => options
    .UseSqlServer(connectionString)
    .AddInterceptors(sp.GetRequiredService<ValidationInterceptor>())   // first
    .AddDataAuditing(sp));                                            // last
```

The auditing interceptor opens its transaction in `SavingChanges`. EF Core reports no failure when
a *later* `SavingChanges` interceptor throws, so the transaction would stay open on the context and
silently roll back whatever that context did next; a later interceptor that suppresses the save
would leave records for changes that were never made. A save on a context configured that way
throws `AuditingConfigurationException` naming the interceptors, rather than risking either.
`OnConfiguring` runs after the `AddDbContext` callback, so move `SaveChanges` interceptors added
there into the callback. Command, connection and transaction interceptors can go anywhere.

`AddDbContextPool`, `AddPooledDbContextFactory` and a singleton `AddDbContextFactory` build the
options once, so one interceptor serves every scope. That works with the package's own providers
(they read `HttpContext`/`AsyncLocal` state at call time), and `AddDataAuditing(sp)` refuses it —
at configuration time, in every environment — when a provider of yours would capture one scope's
user. See [docs/IDENTITY.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IDENTITY.md#8-dbcontext-pooling-and-factories).

If you use a retrying execution strategy (`UseSqlServer(cs, sql => sql.EnableRetryOnFailure())`),
call `SaveChangesAuditedAsync()` / `SaveChangesAudited()` (namespace `Microsoft.EntityFrameworkCore`)
instead of `SaveChangesAsync()`. It runs the save and its audit write inside the strategy, in one
transaction, accepting changes only after the commit — so a retried attempt re-saves and re-audits
exactly once. A plain `SaveChanges` on such a context throws `AuditingConfigurationException`, since
the interceptor cannot open its transaction there.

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
// Everything that happened to one entity, most recent first (key values in key order;
// ForEntity(db, employee) reads them from an instance instead)
var history = await db.AuditEntries
    .ForEntity<Employee>(db, employeeId)
    .OrderByDescending(a => a.TimestampUtc)
    .ToListAsync();

// Everything that happened to one entity type
var allEmployees = db.AuditEntries.ForEntityType<Employee>(db);

// Every record produced by one logical request/operation
var oneRequest = await db.AuditEntries
    .Where(a => a.CorrelationId == correlationId)
    .ToListAsync();
```

`ForEntity`/`ForEntityType` compute the exact stored `EntityType` and `EntityId` and filter by
equality, so the `(EntityType, EntityId, TimestampUtc)` index is used for a seek. Avoid matching the
type by suffix (`EntityType.EndsWith(nameof(Employee))`): that cannot use the index and also returns
`ContractEmployee` rows.

`OldValues`, `NewValues`, `ChangedColumns`, `EntityKeyJson` and `MetadataJson` are stored as JSON
strings — deserialize them with your own DTOs, or read them as-is for display/export.

**A legal value never makes the audit write fail.** Bounded columns (`EntityId` 256, `UserId` 128,
`UserName` 256, `CorrelationId` 128, …, or whatever lengths your `configure` callback sets) are
fitted when a value is longer: a readable prefix, then `#~` and the SHA-256 of the whole value —
deterministic, so lookups and grouping still work (`ForEntity` applies the same rule), and the full
value is kept in `MetadataJson` as `full{Column}` (for example `fullEntityId`). An over-long
`EntityKeyJson` is stored as `null` with the same `fullEntityKeyJson` entry. Without this, a 300-character
string key (valid in an `nvarchar(450)` key column) would fail every save of that entity.

For example, a `Modified` record after an employee's salary was updated, with `Salary` masked:

| Column | Value |
|---|---|
| `Action` | `Modified` |
| `EntityType` | `MyApp.Data.Employee` |
| `UserName` | `alice@example.com` |
| `ChangedColumns` | `["Salary"]` |
| `OldValues` | `{"Id":42,"Salary":"***"}` |
| `NewValues` | `{"Id":42,"Salary":"***"}` |

`ChangedColumns` still says *that* the salary changed; the values themselves never reach the audit
table — masked, not omitted, as
[docs/SENSITIVE-DATA.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/SENSITIVE-DATA.md) describes.

## What it handles

| | |
|---|---|
| **States** | `Added` (old = null), `Modified` (both, changed properties only by default), `Deleted` (new = null) |
| **Keys** | Single, **composite**, shadow and store-generated — resolved from EF metadata, no marker interface |
| **Shadow properties** | Captured by default; they carry the foreign keys and timestamps that explain a change |
| **Owned types** | Folded into the owner's snapshot — including when the owner itself is `Unchanged` |
| **Complex types** | `ComplexProperty` values nested as JSON objects (changes reported as `Address.City`), `ComplexCollection` values as arrays |
| **Primitive collections** | `List<string>`, `int[]` and other primitive-collection properties recorded as JSON arrays, old and new; an array longer than `MaxValueLength` characters is cut after its last whole element that fits, with a marker that gives the real count |
| **Sensitive data** | Common secret names (`Password`, `Token`, `ApiKey`, `Secret`, `Pin`, `Otp`, `SecurityStamp`, …) and framework secret columns (ASP.NET Core Identity tokens, Data Protection keys) masked by default, matched by word (`UserPassword`, `ResetToken`, `client_secret`), plus model configuration or attributes per property; masked, not omitted, unless told otherwise |
| **Exclusion** | `[AuditIgnore]`, `IsAuditIgnored()`, or `IgnoredEntities` / `IgnoredProperties` in configuration |
| **JSON** | Naming policy, indentation, and serializer options for custom value types |
| **Transactions** | The interceptor opens one when the caller has not, so the audit write is atomic with the change |
| **Failure** | Fail-closed by default; fail-open requires a failure handler, which also receives the records if the commit itself fails; an exception from the handler is logged (Critical, event 1107) and never turns a committed save into a failed one. The transaction is released on every exit path, including cancellation and concurrency failures |
| **Identity** | `ICurrentUserProvider` / `ICorrelationIdProvider` — sync, no I/O, no auth-mechanism assumed. HTTP, background jobs, console apps and tests all covered ([docs/IDENTITY.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IDENTITY.md)) |
| **Providers** | Any — the package's only NuGet dependency is `Microsoft.EntityFrameworkCore`. It does carry a `FrameworkReference` to `Microsoft.AspNetCore.App` for the built-in ASP.NET Core integration (see below) |
| **Storage** | One `dbo.AuditEntries` table, ids that sort in creation order in the database's own GUID order (so the clustered key is appended to, not scattered — see `IdGeneration`), UTC-guaranteed timestamps, four purpose-built indexes, over-long values fitted to their columns (never a failed write), four layers of immutability — EF refuses tracked edits, hand-made `AuditEntry` inserts and `ExecuteUpdate`/`ExecuteDelete` on audit rows; raw SQL and other clients are stopped only by the database grants in `docs/sql/audit-immutability.sql`, which production deployments must apply with a runtime login that is **not** `db_owner` (the script refuses one; a separate login applies migrations), or by an append-only ledger table |

## ASP.NET Core integration, included

`ICurrentUserProvider` and `ICorrelationIdProvider` are the two extension points the auditing
pipeline needs and can't answer generically. This package supplies `HttpContext`-backed
implementations of both, in the `Simform.Data.Auditing.AspNetCore` namespace:

- `ICurrentUserProvider`, backed by `HttpContext.User` — reads a configurable, ordered list of
  claim types (defaults handle both a raw JWT's `sub` and ASP.NET Core's claim-mapped
  `NameIdentifier`). Returns no user for an unauthenticated request rather than inventing one.
- `ICorrelationIdProvider`, backed by `Activity.Current`'s W3C trace id, then the request's trace
  identifier, then a generated id. `CorrelationIdMiddleware` resolves it once per request and echoes
  it on the response header (`X-Correlation-ID` by default). Neither an inbound correlation header
  nor a trace continued from an inbound `traceparent` is adopted as the correlation id by default —
  both are caller-controlled, and a client could otherwise file its changes under another request's
  id. A continued trace id is still recorded in the `TraceId` column. Set
  `TrustInboundCorrelationHeader = true` / `TrustInboundTraceParent = true` only behind a gateway
  that sets those headers and strips them from client requests.

Steps 2 and 4 above (`AddDataAuditingForAspNetCore(...)` and `app.UseCorrelationId()`) wire both
in.

### Non-web hosts

For a console tool, a Worker Service, or a background job, use `AddDataAuditing(...)` in place of
step 2's `...ForAspNetCore` call, and supply your own `ICurrentUserProvider` — or use
`AuditContext.BeginScope(...)` with the built-in `AmbientCurrentUserProvider`, an `AsyncLocal`-backed
option shipped for exactly this case, so a background job can attribute a batch of changes to the
user or process that queued it.

A non-web host that never calls `AddDataAuditingForAspNetCore` still resolves the ASP.NET Core
shared framework at restore time (the `FrameworkReference` is unconditional in this package), but
only the core auditing pipeline actually runs — the `Microsoft.EntityFrameworkCore` dependency is
the only package weight it adds.

## Known limitations

### Database-side cascade deletes

**Rows the database deletes by cascade are not audited.** EF Core's default for a required
relationship is `DeleteBehavior.Cascade`. Deleting a principal whose dependents are not loaded sends
one `DELETE` for the principal; the database removes the dependents itself, EF never tracks them, and
only the principal gets a record. Like the set-based operations below, this is inherent to auditing
through the change tracker.

When the dependents' removal must be audited, let EF delete them so that they pass through
`SaveChanges`:

```csharp
modelBuilder.Entity<Order>()
    .HasMany(o => o.Lines).WithOne(l => l.Order)
    .OnDelete(DeleteBehavior.ClientCascade);     // the database no longer cascades

db.Orders.Remove(await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id));
await db.SaveChangesAsync();                     // one Deleted record per line, plus the order
```

`ClientCascade` makes loading the dependents mandatory: deleting a principal whose dependents are
not loaded then fails on the foreign key instead of silently removing unaudited rows.
`AuditCompletenessTests` covers both behaviours.

### Set-based operations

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

They read the affected keys first, then work in chunks of up to 500 rows: load the chunk's old
values, write, re-read new values (for an update), write the chunk's audit records, release the
rows. Memory is bounded by the chunk, not by the operation, and all chunks share one transaction, so
the operation and its records still commit or roll back together.

Each `DELETE`/`UPDATE` (50 rows per statement) matches a row by its key **and** by the values just
read — its concurrency tokens if the entity has any, otherwise every audited scalar column. So a row
another transaction inserted, removed **or changed** in the meantime is never touched:
`AuditConcurrencyException` is thrown and nothing is kept, and a record can never describe a value
the row did not hold or attribute another session's change to the caller. A change made only inside
an owned or complex part is covered when the entity has a concurrency token (a `rowversion` is the
simplest). A targeted row with unsaved in-memory edits is refused, so old values always come from
the database. Set `AuditOptions.BulkOperationMaxRows` to cap how many rows one call may affect.
An `ExecuteUpdate` whose setters assign a primary-key property is refused with an
`InvalidOperationException` before anything is read or written — whether the key is set directly,
through `EF.Property`, or as a swap whose new keys are the old ones in a different order: each row's
new values are re-read under its old key, so a changed key cannot be audited truthfully. Change keys
through `SaveChanges` instead. The source query may be `AsNoTracking()`;
rows are loaded with tracking regardless, because shadow properties (foreign keys, timestamps) only
have values on tracked entities.

That is the honest price of auditing a set-based operation, and it is measurable: on SQLite,
deleting 100,000 rows took about 15 s audited against about 0.2 s unaudited on the author's machine,
and 57–85 s against 0.6–0.75 s on a slower review machine with an owned type in the model (most of
it one audit `INSERT` per row). Absolute times vary with hardware; expect roughly two orders of
magnitude, and measure on your own data before auditing large set-based operations. The wrappers are not covered by `SaveChangesAuditedAsync`: on a context with a
retrying execution strategy, call them inside `strategy.ExecuteAsync(...)` with a transaction you
open yourself.

`ExecuteUpdate`/`ExecuteDelete` aimed at the audit table itself are refused with
`AuditEntryImmutableException`; see Storage above.

## Configuration

Bind from `appsettings.json` (`services.AddDataAuditing(configuration.GetSection("Auditing"))`)
or configure in code:

```csharp
builder.Services.AddDataAuditingForAspNetCore(o =>
{
    o.Enabled = true;
    o.FailureMode = AuditFailureMode.FailClosed;   // default
    o.CaptureMode = AuditCaptureMode.OptOut;       // default; OptIn audits nothing unmarked

    // Configuration-based exclusion, alongside [AuditIgnore] and IsAuditIgnored()
    o.IgnoredEntities  = ["SessionPing", "MyApp.Data.OutboxMessage"];
    o.IgnoredProperties = ["CreatedBy", "UserAccount.InternalNotes"];  // bare or entity-qualified

    // Common secret names (Password, Token, Secret, ApiKey, PrivateKey and related names) are
    // masked by default, matched by word: Token also masks ResetToken and refresh_token. Add your
    // own words; exempt a specific over-masked property by exact name; Clear() to take full control.
    o.SensitivePropertyNames.Add("NationalId");
    o.NonSensitivePropertyNames.Add("TokenCount");
    o.SensitiveBehavior = SensitiveValueBehavior.Mask;   // default: masked, not dropped

    o.Json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.Json.WriteIndented = false;
});
```

`IgnoredProperties` drops a property entirely; `SensitivePropertyNames` keeps it and masks the
value. Prefer masking for secrets — omitting makes a changed password indistinguishable from an
unchanged one. Removing a word from `SensitivePropertyNames` does not unmask a property another
word still matches (removing `"RefreshToken"` leaves `RefreshToken` masked by `"Token"`); use
`NonSensitivePropertyNames` for that. Full guide, including the two places redaction deliberately does not reach and the
security implications of what an audit snapshot contains, in
[docs/SENSITIVE-DATA.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/SENSITIVE-DATA.md).

Quick option reference:

| Option | Default | What it does |
|---|---|---|
| `Enabled` | `true` | Kill switch — `false` makes the interceptor a no-op. |
| `FailureMode` | `FailClosed` | `FailClosed` rolls back the business write if the audit write fails and detaches the affected entities, so the context never claims what the database does not hold (discard the context afterwards); `FailOpen` commits anyway and hands the failed records to a registered `IAuditFailureHandler`. |
| `RollBackCallerTransactionOnFailure` | `true` | With `FailClosed`, when the save (or an audited bulk operation) runs inside a transaction **the caller** owns — `BeginTransaction` or a `TransactionScope` — that transaction is rolled back before `AuditWriteException` is thrown, including any earlier work in it, and can no longer be committed. Without this, a caller that catches the exception and commits would keep rows with no audit records. Set `false` only if your code always rolls back on `AuditWriteException`. |
| `CaptureMode` | `OptOut` | `OptOut` audits everything except what's excluded; `OptIn` audits nothing unless explicitly marked. |
| `ModifiedValues` | `ChangedOnly` | `ChangedOnly` captures only properties EF reports as modified; `AllProperties` captures the whole row regardless. |
| `OwnedEntities` | `NestInOwner` | Folds an owned type's change into the owner's snapshot, including when the owner itself is `Unchanged`. |
| `SensitivePropertyNames` | Common secret names | Names masked wherever they appear, matched by word and case-insensitively: a property is sensitive when consecutive words of its name (split at case changes, digits, `_ - .`) spell an entry. Pre-populated with `AuditingDefaults.CommonSensitivePropertyNames`. |
| `SensitiveEntityProperties` | Identity tokens, Data Protection keys | `"TypeName.PropertyName"` rules that mask a property because of the type declaring it (base types and generic definitions included), for secrets in generically named columns. Pre-populated with `AuditingDefaults.FrameworkSensitiveProperties`: `IdentityUserToken.Value` (authenticator keys, recovery codes) and `DataProtectionKey.Xml` (the key ring). |
| `NonSensitivePropertyNames` | empty | Exact property names (case-insensitive) exempt from `SensitivePropertyNames`, for over-masked names like `TokenCount`. Does not override `[AuditMasked]` / `IsAuditMasked()`. |
| `SensitiveBehavior` | `Mask` | `Mask` keeps the property with its value replaced by `MaskText` (`"***"`); `Omit` drops the property entirely. |
| `MaxValueLength` | `8192` | Longest captured value; longer strings and byte arrays are truncated with a marker (byte arrays also record their original length), never splitting a surrogate pair. For a primitive collection it bounds the whole JSON array: whole elements are kept in order while they fit, then a marker gives the real item count. At least `AuditOptions.MinimumMaxValueLength` (16). |
| `BulkOperationMaxRows` | `null` | Most rows one `AuditedBulkOperations` call may affect; over it, the call throws before changing anything. `null` = no limit. Must be greater than zero when set. |
| `IdGeneration` | `Automatic` | How `AuditEntry.Id` is generated. `Automatic` picks `SqlServerSequential` on the SQL Server provider — SQL Server sorts a `uniqueidentifier` by its last six bytes first, so a plain version 7 GUID fragmented the clustered key to 99% in testing — and `Version7` (RFC 9562, with a counter so ids within one millisecond still increase) everywhere else. Either way ids sort in creation order, also across several app instances (both schemes follow the clock, to within the instances' clock skew). |

Options are validated at startup (`ValidateOnStart`): `MaxValueLength` below 16, a non-positive `BulkOperationMaxRows`, a null `MaskText` or
name list, an undefined enum value, or — for the ASP.NET Core options — an empty `CorrelationHeader`
or a non-positive `MaxCorrelationIdLength` throws `OptionsValidationException` when the host starts
(or, without a host, when the options are first resolved), instead of failing every audited save
later.

---

## About this repository

The rest of this document is for people working *on* this package — cloning the repo, running the
test suite, packing and publishing a new version — rather than just consuming it.

### Solution layout

| Path | Purpose | Packable |
|---|---|---|
| [nuget/Simform.Data.Auditing/](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/tree/main/nuget/Simform.Data.Auditing) | The whole package. Core auditing (EF Core + one `PackageReference`, no provider package, no `.Relational`) plus built-in ASP.NET Core integration under the `Simform.Data.Auditing.AspNetCore` namespace, via `FrameworkReference` so it adds no extra NuGet dependencies. Was two packages through `1.0.0`; merged into one at `2.0.0` — see [docs/IMPLEMENTATION-NOTES.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IMPLEMENTATION-NOTES.md) §12 for the trade-off. | yes |
| [Demo/Simform.Data.Auditing.ExternalDemo.Api/](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/tree/main/Demo/Simform.Data.Auditing.ExternalDemo.Api) | A **separate solution**, consuming the package as an ordinary NuGet `PackageReference` from a local feed — proves the packed `.nupkg` is actually installable. Department/Employee HR API, MVC controllers, Swagger. | no |
| [tests/Simform.Data.Auditing.Tests/](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/tree/main/tests/Simform.Data.Auditing.Tests) | 291 tests: 269 behavioural on SQLite in-memory (proves the core has no SQL Server coupling) + 22 integration tests re-run against real SQL Server (LocalDB by default; set `SIMFORM_AUDITING_TEST_SQLSERVER` to another instance name for Windows authentication, or to a full connection string without a database name for SQL authentication). | no |

`samples/Simform.Data.Auditing.Demo.Api/` — the in-repo, `ProjectReference`-based demo that exercised
each hard case individually (composite keys, owned types, sensitive properties, bulk operations) —
was removed once the same cases were fully covered by asserted tests instead of a manually-run one;
see [docs/IMPLEMENTATION-NOTES.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IMPLEMENTATION-NOTES.md) for the record.

### Commands

```bash
dotnet build                         # 0 warnings, 0 errors
dotnet test                          # 291 passing (with no SQL Server reachable: 269 pass, 22 skip cleanly)
dotnet pack -c Release -o artifacts  # Simform.Data.Auditing.4.0.0.nupkg/.snupkg

# External-consumer demo — a separate solution; see Demo/.../README.md
dotnet pack -c Release -o artifacts               # produces the packages the demo restores
cd Demo && dotnet tool restore && dotnet restore
dotnet dotnet-ef database update --project Simform.Data.Auditing.ExternalDemo.Api
dotnet run --project Simform.Data.Auditing.ExternalDemo.Api
```

The demo auto-applies migrations in Development and serves Swagger UI at `/swagger`. It targets SQL
Server LocalDB by default. It has no identity provider, so in Development send `X-Dev-User` (and
optionally `X-Dev-Tenant`) to say who is acting. That header provider is registered only in
Development, and the demo's `/api/audits` endpoints return 404 outside it.

### Continuous integration

[`.github/workflows/ci.yml`](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/.github/workflows/ci.yml)
runs on every push to `main` and every pull request: restore, Release build, a vulnerable-package
check, and the full test suite against a throwaway SQL Server 2022 container (its `sa` password is
generated per run and masked — no repository secret). It runs twice, against the pinned EF Core and
the newest EF Core 10.0.x on nuget.org, and fails if any test was skipped, so the SQL Server tier
cannot silently stop running. `publish.yml` calls it first and publishes only if it passes.

### Build conventions

- **.NET 10**, **EF Core 10.0.12**. `global.json` pins the SDK. The package's EF Core dependency is
  bounded `[10.0.12, 11.0.0)` because it uses an EF internal API (EF1001); build against another
  patch with `-p:EfCoreVersion=...`.
- **Central Package Management** — every version lives in [Directory.Packages.props](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/Directory.Packages.props).
- **`TreatWarningsAsErrors`**, `latest-recommended` analysers, and NuGet vulnerability auditing on
  every project. This caught two vulnerable transitive packages before a line of code existed.
- [nuget.config](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/nuget.config) clears machine-wide feeds and uses nuget.org only.

### Design and further reading

- [docs/ARCHITECTURE.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/ARCHITECTURE.md) — the full design: structure, classes, data flow,
  audit schema, dependency flow, EF Core interceptor considerations, eighteen design questions,
  risks, package structure, initial vs production scope.
- [docs/PERSISTENCE.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/PERSISTENCE.md) — the storage model column by column, how entries are
  persisted, how transactions are handled, what happens when the audit write fails, and the
  immutability and indexing strategy.
- [docs/IDENTITY.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IDENTITY.md) — `ICurrentUserProvider` / `ICorrelationIdProvider`, a full
  ASP.NET Core worked example, patterns for background jobs / console apps / tests, and exactly what
  happens on an unauthenticated request.
- [docs/SENSITIVE-DATA.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/SENSITIVE-DATA.md) — both exclusion mechanisms, why common
  secret names are masked by default, the two places redaction does not reach, and the security
  implications of what an audit snapshot contains.
- [docs/PACKAGING.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/PACKAGING.md) — package metadata, exact commands for build/test/pack/local
  feed/install/update/inspect, and the end-to-end verification against `Demo/`.
- [docs/PUBLISHING.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/PUBLISHING.md) — the ten-point pre-publish checklist with results, and
  how `Demo/` moves from the local feed to the published package. Releases go out through
  [`.github/workflows/publish.yml`](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/.github/workflows/publish.yml) (NuGet Trusted Publishing — no
  API key stored anywhere). Earlier versions of
  [`Simform.Data.Auditing`](https://www.nuget.org/packages/Simform.Data.Auditing) (`0.1.0`, `1.0.0`,
  `2.0.0`) are on nuget.org.
  [`Simform.Data.Auditing.AspNetCore`](https://www.nuget.org/packages/Simform.Data.Auditing.AspNetCore)
  was published alongside them through `1.0.0`, then merged into the core package at `2.0.0` — see
  [docs/IMPLEMENTATION-NOTES.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IMPLEMENTATION-NOTES.md) §12.
- [docs/sql/audit-immutability.sql](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/sql/audit-immutability.sql) — the database-level
  append-only grants, which are the only layer that stops a compromised application.
- [docs/IMPLEMENTATION-NOTES.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/IMPLEMENTATION-NOTES.md) — where the built code deviates from
  the proposal, why, and the SQL Server verification results.
- [docs/RELEASE-CHECKLIST.md](https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/docs/RELEASE-CHECKLIST.md) — what must be true
  before this repository is made public or a new version is published.

Three things worth knowing before reading the code:

1. **Capture is two-phase.** Original values are read in `SavingChangesAsync`; current values and
   store-generated keys only exist in `SavedChangesAsync`. A single-phase design records
   `EntityId = 0` for every inserted row.
2. **`SavedChanges` fires after EF's implicit commit**, so the interceptor opens the transaction
   itself when the caller has none — otherwise the audit write is not actually atomic with the
   business write, however much it looks like it.
3. **Register the interceptor scoped.** A singleton captures the first request's user provider and
   attributes every subsequent change to that user. The `AddDataAuditing(sp)` overload exists to
   make the correct wiring the easy one.
