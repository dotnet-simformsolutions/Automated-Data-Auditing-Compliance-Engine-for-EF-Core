# Simform.Data.Auditing — Architecture Proposal

**Status:** approved and implemented. See `IMPLEMENTATION-NOTES.md` for where the built code
deviates from this proposal, and why — including, at `IMPLEMENTATION-NOTES.md` §12, the two-package
structure below being merged into one package on review, after publishing. The folder names below
are also historical: `src/` is now `nuget/`, `external-demo/` is now `Demo/`, and `samples/` was
removed once its hard cases were fully covered by asserted tests instead of a manually-run demo —
see `IMPLEMENTATION-NOTES.md` for the current layout.
**Target:** .NET 10 / EF Core 10 / C# latest.

---

## 1. Proposed solution structure

```
Simform.Data.Auditing/
├─ Simform.Data.Auditing.slnx          # .NET 10 XML solution format
├─ Directory.Build.props               # TFM, nullable, warnings-as-errors, analyzers
├─ Directory.Packages.props            # central package management (one version per package)
├─ nuget.config                        # pinned to nuget.org only
├─ global.json                         # SDK 10.0.100, rollForward latestFeature
├─ .editorconfig                       # file-scoped namespaces, style rules enforced in build
├─ docs/ARCHITECTURE.md                # this document
│
├─ src/
│  ├─ Directory.Build.props            # packaging defaults for shippable projects only
│  │
│  ├─ Simform.Data.Auditing/                 ← NuGet package #1 (no ASP.NET Core)
│  │  ├─ Abstractions/
│  │  ├─ Configuration/
│  │  ├─ Interception/
│  │  ├─ Model/
│  │  ├─ Persistence/
│  │  ├─ Redaction/
│  │  ├─ Serialization/
│  │  ├─ DependencyInjection/
│  │  └─ Internal/
│  │
│  └─ Simform.Data.Auditing.AspNetCore/      ← NuGet package #2
│     ├─ Providers/
│     ├─ Middleware/
│     └─ DependencyInjection/
│
├─ samples/
│  └─ Simform.Data.Auditing.Demo.Api/        ← not packable
│     ├─ Data/ Data/Entities/
│     ├─ Endpoints/
│     └─ Migrations/
│
└─ tests/
   └─ Simform.Data.Auditing.Tests/           ← not packable
      ├─ Fixtures/ Interception/ Serialization/ Redaction/ Integration/
```

### Why exactly these four projects

| Project | Justification |
|---|---|
| `Simform.Data.Auditing` | The requirement "must not depend on ASP.NET Core" is only real if the compiler enforces it. A separate assembly referencing *only* `Microsoft.EntityFrameworkCore` + `Microsoft.Extensions.*` abstractions makes an accidental `HttpContext` reference a build error rather than a code-review catch. |
| `Simform.Data.Auditing.AspNetCore` | `ICurrentUserProvider` and `ICorrelationIdProvider` are the only two host-coupled concerns. Splitting them out keeps the core usable from worker services, Functions, console tools and message consumers — which is where a lot of un-audited writes actually happen. Uses `FrameworkReference`, so it adds **zero** package dependencies to consumers. |
| `Simform.Data.Auditing.Demo.Api` | A package whose whole value proposition is "you write no audit code" must be demonstrated end-to-end against a real provider, with real migrations and real HTTP requests. This is the acceptance test for the package. |
| `Simform.Data.Auditing.Tests` | The correctness claims here (old vs new values, composite keys, owned types, redaction, fail-closed) are exactly the kind that regress silently. Tests run on **SQLite in-memory**, which doubles as proof that the core has no SQL Server coupling. |

### Projects deliberately **not** created

- **`Simform.Data.Auditing.SqlServer`** — there is nothing provider-specific to put in it. Provider independence is achieved by going through EF metadata (`IEntityType`/`IProperty`/`IKey`), not by shipping an assembly per database. The two knobs that *are* provider-flavoured (JSON column type, transaction capability) are an option and an abstraction, not a package.
- **`Simform.Data.Auditing.Abstractions`** — a fourth package for four interfaces is a versioning liability with no consumer benefit at this size. Revisit only if a third-party sink ecosystem appears.
- **`.Analyzers`** — a Roslyn analyzer flagging un-audited `ExecuteUpdate`/`ExecuteDelete` is genuinely valuable, but it is production scope, not initial scope.

---

## 2. Project responsibilities

### `Simform.Data.Auditing` (core)
Owns: change detection, snapshotting, key resolution, redaction, JSON serialization, the `AuditEntry` entity and its EF mapping, persistence, transaction strategy, failure policy, DI registration.
Knows nothing about: HTTP, claims, middleware, SQL Server.

### `Simform.Data.Auditing.AspNetCore`
Owns: `HttpContextCurrentUserProvider`, `HttpContextCorrelationIdProvider`, `CorrelationIdMiddleware`, and the `AddDataAuditingForAspNetCore()` registration that wires them in.
That is its entire surface area. It contains no auditing logic.

### `Simform.Data.Auditing.Demo.Api`
A minimal-API CRUD surface over a small model chosen to exercise every hard case: a single-key entity, a **composite-key** entity, an **owned type**, a **shadow property**, and a **sensitive property** (`PasswordHash`).

### `Simform.Data.Auditing.Tests`
Behavioural tests against SQLite in-memory, plus unit tests for the redaction policy and the serializer.

---

## 3. Main classes and interfaces

### Abstractions (the only things an application implements)

```csharp
public interface ICurrentUserProvider
{
    // Sync by contract: this runs on the SaveChanges hot path and must not do I/O.
    // Hosts needing async resolution do it in middleware and stash the result.
    AuditUser? GetCurrentUser();
}

public readonly record struct AuditUser(string UserId, string? UserName = null, string? TenantId = null);

public interface ICorrelationIdProvider
{
    string GetCorrelationId();
}

public interface IAuditSink
{
    ValueTask WriteAsync(IReadOnlyList<AuditEntry> records, AuditWriteContext context, CancellationToken ct);
}

public interface IAuditFailureHandler          // only consulted in FailOpen mode
{
    ValueTask OnAuditFailedAsync(IReadOnlyList<AuditEntry> records, Exception error, CancellationToken ct);
    void OnAuditFailed(IReadOnlyList<AuditEntry> records, Exception error);   // sync SaveChanges; default runs the async one on the thread pool
}

public interface IAuditMetadataEnricher        // optional, additive metadata
{
    void Enrich(AuditEntry record, EntityEntry entry, IDictionary<string, object?> metadata);
}
```

### Model

```csharp
public enum AuditAction : byte { Added = 1, Modified = 2, Deleted = 3 }

public sealed class AuditEntry            // immutable: init-only, no public setters
{
    public Guid Id { get; init; }                      // sequential GUID in the database's sort order (built: AuditOptions.IdGeneration)
    public DateTimeOffset OccurredAtUtc { get; init; }
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public string? TenantId { get; init; }
    public string EntityType { get; init; }            // IEntityType.Name (handles TPH/owned)
    public string? ClrTypeName { get; init; }
    public string EntityId { get; init; }              // canonical key string
    public string? EntityKeyJson { get; init; }        // composite keys, machine-readable
    public AuditAction Action { get; init; }
    public string? OldValues { get; init; }
    public string? NewValues { get; init; }
    public string? ChangedColumns { get; init; }       // JSON array of property names
    public string? CorrelationId { get; init; }
    public string? TraceId { get; init; }
    public string? Source { get; init; }
    public string? MetadataJson { get; init; }
    public int SchemaVersion { get; init; }            // record-format version, for forward migration
}
```

### Interception

```csharp
// Registered SCOPED. See §7 for why this matters.
public sealed class AuditSaveChangesInterceptor : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(...);   // capture
    public override ValueTask<int> SavedChangesAsync(...);                        // finalize + persist
    public override Task SaveChangesFailedAsync(...);                             // discard + rollback
}

internal sealed class AuditCaptureBuffer          // per-SaveChanges state, never on the interceptor
{
    IReadOnlyList<PendingAuditEntry> Pending { get; }
}

internal sealed class PendingAuditEntry           // holds EntityEntry so keys can be re-read post-save
{
    EntityEntry Entry { get; }
    AuditAction Action { get; }
    IReadOnlyDictionary<string, object?>? OldValues { get; }   // captured PRE-save
    IReadOnlyDictionary<string, object?>? NewValues { get; }   // finalized POST-save
    IReadOnlyList<string> ChangedProperties { get; }
}
```

### Planning and configuration

```csharp
// Computed ONCE per IEntityType and cached as an EF model annotation. See §8 Q17.
internal sealed class AuditEntityPlan
{
    bool IsAudited { get; }
    IReadOnlyList<IProperty> KeyProperties { get; }
    IReadOnlyList<AuditPropertyPlan> Properties { get; }   // include / mask / skip already decided
    IReadOnlyList<INavigation> OwnedNavigations { get; }
}

public sealed class AuditOptions
{
    public bool Enabled { get; set; } = true;
    public AuditFailureMode FailureMode { get; set; } = AuditFailureMode.FailClosed;
    public AuditCaptureMode CaptureMode { get; set; } = AuditCaptureMode.OptOut;   // audit all, minus exclusions
    public ModifiedValueCapture ModifiedValues { get; set; } = ModifiedValueCapture.ChangedOnly;
    public bool IncludeShadowProperties { get; set; } = true;
    public bool IncludeConcurrencyTokens { get; set; }
    public OwnedEntityHandling OwnedEntities { get; set; } = OwnedEntityHandling.NestInOwner;
    public int MaxValueLength { get; set; } = 8 * 1024;    // per-property truncation guard
    public IList<string> SensitivePropertyNames { get; set; }      // masked by default — see Q9
        = [.. AuditingDefaults.CommonSensitivePropertyNames];     // Password, PasswordHash, Token, ApiKey, Ssn, ... (matched by word)
    public IList<string> NonSensitivePropertyNames { get; set; } = [];   // exact-name exemptions, e.g. TokenCount
    public SensitiveValueBehavior SensitiveBehavior { get; set; } = SensitiveValueBehavior.Mask;
    public string? SourceName { get; set; }
}

public enum AuditFailureMode { FailClosed, FailOpen }
public enum AuditCaptureMode { OptOut, OptIn }
public enum ModifiedValueCapture { ChangedOnly, AllProperties }
public enum OwnedEntityHandling { NestInOwner, SeparateRecords, Ignore }
public enum SensitiveValueBehavior { Mask, Omit }
```

### Registration surface

```csharp
// Core — host-agnostic
services.AddDataAuditing(options => { /* ... */ })
        .WithCurrentUser<MyCurrentUserProvider>()
        .WithSink<MySink>();

services.AddDbContext<AppDbContext>((sp, o) => o
    .UseSqlServer(cs)
    .AddDataAuditing(sp));                   // resolves the SCOPED interceptor correctly

// Model
modelBuilder.ApplyAuditingConfiguration();      // maps AuditEntry + indexes
modelBuilder.Entity<User>().Property(u => u.PasswordHash).IsAuditIgnored();
modelBuilder.Entity<Session>().IsAuditIgnored();

// ASP.NET Core
services.AddDataAuditingForAspNetCore(o => o.CorrelationHeader = "X-Correlation-ID");
app.UseCorrelationId();
```

---

## 4. Data flow

```
HTTP request
   │
   ├─► CorrelationIdMiddleware
   │      reads X-Correlation-ID → else Activity.Current.TraceId → else GUID v7
   │      stores on HttpContext.Items, echoes on response, pushes into log scope
   │
   ├─► Endpoint / service mutates entities  (NO audit code here — this is the whole point)
   │
   └─► dbContext.SaveChangesAsync(ct)
          │
          │  EF Core runs DetectChanges
          ▼
      ┌─────────────────────────────────────────────────────────────────┐
      │ SavingChangesAsync                     ── PHASE 1: CAPTURE ──   │
      │  0. early exit if disabled / no tracked changes                 │
      │  1. ensure a transaction is open (begin one if the caller has   │
      │     none) so phase 2 can still be atomic — see §8 Q11           │
      │  2. resolve user (ICurrentUserProvider) + correlation id, ONCE  │
      │  3. for each ChangeTracker entry:                               │
      │       • look up cached AuditEntityPlan for its IEntityType      │
      │       • skip AuditEntry itself, excluded types, keyless types  │
      │       • Added    → OldValues = null                             │
      │       • Modified → OldValues = PropertyEntry.OriginalValue      │
      │       • Deleted  → OldValues = PropertyEntry.OriginalValue      │
      │       • fold owned-entity entries into their owner              │
      │       • apply redaction (mask / omit), truncate oversized       │
      │  4. stash PendingAuditEntry list (holding the EntityEntry refs) │
      └─────────────────────────────────────────────────────────────────┘
          │
          │  EF executes the batch: INSERT/UPDATE/DELETE
          │  store-generated keys, computed columns and rowversions
          │  are now materialised back onto the tracked entities
          ▼
      ┌─────────────────────────────────────────────────────────────────┐
      │ SavedChangesAsync                     ── PHASE 2: FINALIZE ──   │
      │  5. re-read each PendingAuditEntry's EntityEntry:               │
      │       • EntityId is NOW resolvable for Added entities           │
      │       • Added / Modified → NewValues = CurrentValue             │
      │       • Deleted          → NewValues = null                     │
      │  6. serialize to JSON (cached JsonSerializerOptions, pooled     │
      │     Utf8JsonWriter — no intermediate dictionaries)              │
      │  7. IAuditSink.WriteAsync(records, ct)                          │
      │       default sink (3.0.0): rows added to the SAME DbContext,   │
      │       only those entries saved via IDatabase.SaveChanges, in    │
      │       the SAME transaction, then detached; no nested SaveChanges│
      │  8. commit the transaction if this interceptor opened it        │
      └─────────────────────────────────────────────────────────────────┘
          │
          ├─ success ─► return affected row count to the caller
          │
          └─ failure ─► FailClosed: rollback, rethrow (business write undone)
                        FailOpen:   rollback audit only, log + IAuditFailureHandler,
                                    commit business write, return normally
```

`SaveChangesFailedAsync` discards the buffer and rolls back any transaction the interceptor opened.

> **As built (3.0.0).** The proposal's "separate un-instrumented `DbContext`" sink became, in the
> implementation, a write through the audited context itself. Since 3.0.0 it no longer calls a nested
> `SaveChanges()`: `DbContextAuditSink` adds the audit rows and hands exactly those entries to EF's
> provider-level `IDatabase.SaveChanges(IList<IUpdateEntry>)` inside the same transaction, then
> detaches them whatever the outcome — so no business change is re-run, no unrelated pending edit
> is persisted, no `SaveChanges` interceptor runs for the audit write, and no audit row stays
> tracked. The transaction the interceptor opens is released on **every** exit path — failure,
> concurrency exception and cancellation included, not just `SaveChangesFailed`. If the commit
> itself throws under `FailOpen`, the records go to `IAuditFailureHandler` and the commit exception
> is rethrown. When the transaction is not committed after EF accepted the changes, those entries
> are detached so the context does not claim data the database does not hold. See
> [`PERSISTENCE.md`](PERSISTENCE.md) and `IMPLEMENTATION-NOTES.md` §16.

---

## 5. Audit database schema

```sql
CREATE TABLE dbo.AuditRecords
(
    Id              UNIQUEIDENTIFIER  NOT NULL,     -- sequential in SQL Server order (built: IdGeneration.SqlServerSequential; plain v7 fragments)
    OccurredAtUtc   DATETIMEOFFSET(7) NOT NULL,
    UserId          NVARCHAR(128)     NULL,
    UserName        NVARCHAR(256)     NULL,
    TenantId        NVARCHAR(128)     NULL,
    EntityType      NVARCHAR(256)     NOT NULL,     -- IEntityType.Name
    ClrTypeName     NVARCHAR(256)     NULL,         -- concrete CLR type (TPH discrimination)
    EntityId        NVARCHAR(256)     NOT NULL,     -- canonical key string
    EntityKeyJson   NVARCHAR(1024)    NULL,         -- {"TenantId":7,"OrderId":"..."} for composites
    Action          TINYINT           NOT NULL,     -- 1 Added, 2 Modified, 3 Deleted
    OldValues       NVARCHAR(MAX)     NULL,         -- NULL for Added
    NewValues       NVARCHAR(MAX)     NULL,         -- NULL for Deleted
    ChangedColumns  NVARCHAR(MAX)     NULL,         -- ["Email","Status"]
    CorrelationId   NVARCHAR(128)     NULL,
    TraceId         NVARCHAR(32)      NULL,         -- W3C trace id, joins audit <-> telemetry
    Source          NVARCHAR(128)     NULL,         -- service/app name
    MetadataJson    NVARCHAR(MAX)     NULL,         -- extensible bag (IP, client, job id...)
    SchemaVersion   INT               NOT NULL,     -- record-format version

    CONSTRAINT PK_AuditRecords PRIMARY KEY CLUSTERED (Id)
);

-- "show me the history of this entity" — the dominant read pattern
CREATE INDEX IX_AuditRecords_Entity
    ON dbo.AuditRecords (EntityType, EntityId, OccurredAtUtc DESC);

-- "what did this user do", "what happened in this request", retention sweeps
CREATE INDEX IX_AuditRecords_User        ON dbo.AuditRecords (UserId, OccurredAtUtc DESC);
CREATE INDEX IX_AuditRecords_Correlation ON dbo.AuditRecords (CorrelationId);
CREATE INDEX IX_AuditRecords_OccurredAt  ON dbo.AuditRecords (OccurredAtUtc);
```

**Column types are options, not hard-coded.** `AuditOptions.Storage` exposes `JsonColumnType` (default `nvarchar(max)`; set to `json` on SQL Server 2025 or `jsonb` on PostgreSQL) plus `TableName`/`SchemaName`. That is the only provider-aware surface in the package.

### Immutability

Three layers, because one is not enough:

1. **Type level** — `AuditEntry` is `sealed` with `init`-only properties.
2. **EF level** — an `AuditImmutabilityInterceptor` throws if any `AuditEntry` entry reaches `SaveChanges` in `Modified` or `Deleted` state. *As built (3.0.0):* `AuditSetBasedWriteGuard`, a query interceptor attached by `AddDataAuditing(sp)`, also refuses `ExecuteUpdate`/`ExecuteDelete` targeting `AuditEntry`. Raw SQL is out of its reach; only layer 3 covers that.
3. **Database level** *(production)* — `DENY UPDATE, DELETE ON dbo.AuditRecords` to the application principal; writes go through an INSERT-only role. *As built:* the shipped script also denies `ALTER` (which `TRUNCATE` needs) and refuses a runtime principal that is `db_owner` or can create and impersonate users, because no object-level deny constrains an owner. Optionally a SQL Server 2022+ **append-only ledger table**, which makes tampering cryptographically detectable.

Layer 3 is the only one that stops a compromised application. Layers 1–2 stop accidents.

---

## 6. Dependency flow

```
        Microsoft.EntityFrameworkCore      Microsoft.Extensions.{DI,Logging,Options}.Abstractions
                    │                                        │
                    └──────────────┬─────────────────────────┘
                                   ▼
                      Simform.Data.Auditing            ← no ASP.NET Core, no .Relational,
                                   │                      no provider package
                    ┌──────────────┴──────────────┐
                    ▼                             ▼
   Simform.Data.Auditing.AspNetCore         Simform.Data.Auditing.Tests
   (FrameworkReference                           (+ EFCore.Sqlite)
    Microsoft.AspNetCore.App)
                    │
                    ▼
        Simform.Data.Auditing.Demo.Api
        (+ EFCore.SqlServer, EFCore.Design)
```

Dependencies point one way only. The core cannot see ASP.NET Core, and nothing in the graph forces a database provider on a consumer.

Deliberately **absent** from the core: `Microsoft.EntityFrameworkCore.Relational`. Referencing it would be convenient (`Database.IsRelational()`, `BeginTransaction`) but would rule out non-relational providers. The transaction concern is handled behind `IAuditTransactionStrategy` instead (Q11, Q18).

---

## 7. Important EF Core interceptor considerations

These are the details that decide whether this works or produces subtly wrong audit data.

**1. `SavingChanges` fires after `DetectChanges`, before SQL generation.** That is the only moment `OriginalValue` is both populated and unmodified. Do not call `ChangeTracker.DetectChanges()` again — EF has already done it, and doing it twice is pure cost.

**2. `SavedChanges` fires after EF has committed its implicit transaction.** This is the single most-missed fact about the API. If the interceptor lets EF own the transaction and then writes audit rows in `SavedChangesAsync`, the audit write is **not** in the same transaction and the atomicity is a fiction. The fix is for the interceptor to open the transaction itself in `SavingChangesAsync` (Q11).

**3. Store-generated values do not exist before the batch runs.** Identity/sequence keys, `DEFAULT` columns, computed columns and `rowversion` are only populated after execution. Any design that builds the complete audit record in `SavingChanges` writes `EntityId = 0` for every inserted row. Hence the two-phase capture/finalize split.

**4. Interceptor lifetime is a trap.** `AddInterceptors(new AuditSaveChangesInterceptor(...))` creates a **singleton** that captures whatever it was constructed with. If it captures a scoped `ICurrentUserProvider`, every request is attributed to the first user who ever hit the process. Register the interceptor as **scoped** and resolve it through the `(sp, options)` overload of `AddDbContext`.

**5. The interceptor must be stateless.** Even registered scoped, a `DbContext` can execute `SaveChanges` more than once per scope, and `SaveChangesAsync` can be re-entered. Per-save state lives in an `AuditCaptureBuffer` keyed by the `DbContext` instance, never in a field on the interceptor.

**6. `EntityEntry` references stay valid across the save.** Holding them is what makes phase 2 possible. They must not be re-enumerated from `ChangeTracker.Entries()` in `SavedChanges` — by then states have been reset to `Unchanged`/`Detached`.

**7. Deleted entries become `Detached` after save.** Their values must be fully captured in phase 1; only `Added`/`Modified` entries are re-read in phase 2.

**8. Value converters.** `PropertyEntry.CurrentValue` returns the **model** value (e.g. the enum), not the provider value (the `int`). Snapshotting model values is the right choice — audit logs are read by humans — but it must be documented, because the JSON will not always match the column contents.

**9. `SaveChanges` can be called with `acceptAllChangesOnSuccess: false`.** Both overloads and both sync/async pairs must be intercepted, or auditing silently disappears for callers using the less common overload.

**10. Async and cancellation.** Every path is `async`, every call takes the caller's `CancellationToken`, and all library awaits use `ConfigureAwait(false)`. The sync `SavingChanges`/`SavedChanges` overrides are implemented too — and must not block on the async ones.

---

## 8. The eighteen design questions

### Q1. How should the interceptor capture original values?

In `SavingChangesAsync`, via `entry.Properties[p].OriginalValue`, driven by the cached `AuditEntityPlan`'s property list rather than reflection. EF's `PropertyEntry` uses compiled accessors and covers shadow properties, so no reflection is needed anywhere.

**The honest caveat:** for a *disconnected* entity that was `Attach`ed and marked `Modified` without being loaded, `OriginalValue == CurrentValue` — EF has no idea what the database held. The audit record would then claim "changed from X to X". Three responses, in order of preference:

- Document load-then-modify as the supported pattern (it is also the pattern that makes concurrency tokens work).
- Offer an opt-in `OriginalValueSource.DatabaseValues` that calls `entry.GetDatabaseValuesAsync(ct)` for entries whose original values are untrustworthy. Costs one extra round trip per entity — off by default, and it must be off by default.
- Detect the case and record `"originalValuesUnavailable": true` in `MetadataJson` rather than silently lying.

### Q2. How should it capture current values?

In `SavedChangesAsync`, via `PropertyEntry.CurrentValue`, after the batch has executed and store-generated values have been materialised back onto the entities. Capturing current values in phase 1 would lose identity keys, `DEFAULT`s, computed columns and `rowversion`.

### Q3. How should Added / Modified / Deleted states be handled?

| State | OldValues | NewValues | Notes |
|---|---|---|---|
| `Added` | `null` | full snapshot (post-save) | `EntityId` only resolvable in phase 2 |
| `Modified` | original values | current values | default to **changed properties + key** only |
| `Deleted` | original values (full) | `null` | entry is `Detached` after save — capture fully in phase 1 |

The `EntityState` is snapshotted in phase 1, because after `SaveChanges` every entry has been reset and the original state is gone.

Two refinements worth having:

- A `Modified` entry where no property is actually modified (a common false positive from `Update()` on an unchanged graph) produces **no** audit record.
- Soft deletes present as `Modified` with `IsDeleted = true`. An optional `IAuditActionResolver` lets an application map that to `AuditAction.Deleted`, so the trail reflects intent rather than storage mechanics. Production scope.

### Q4. How should primary keys be detected generically?

`entry.Metadata.FindPrimaryKey()` returns the `IKey`; `IKey.Properties` gives the ordered key properties; values come from `entry.Property(p.Name).CurrentValue`. No marker interface, no `IEntity<TKey>` constraint, no reflection — and shadow keys work for free.

If `FindPrimaryKey()` is `null` (keyless entity type — a view or a raw-SQL projection), the entry is skipped and logged once per entity type. Auditing a row you cannot identify is not useful.

### Q5. How should composite primary keys be handled?

Two columns, because the two use cases differ:

- **`EntityId`** — a canonical string for indexing and display. Ordered by `IKey.Properties` order, `InvariantCulture`, `|`-joined: `TenantId=7|OrderId=3f2a…`. Single-key entities use the bare value, so the common case stays readable and joinable.
- **`EntityKeyJson`** — `{"TenantId":7,"OrderId":"3f2a…"}` for machine consumption and typed reconstruction.

Formatting rules must be pinned down or the index becomes useless: `DateTime`/`DateTimeOffset` as round-trip `"O"`, `byte[]` as Base64, `Guid` as `"D"`, everything else `IFormattable.ToString(null, InvariantCulture)`. Separator characters occurring inside a value are escaped.

### Q6. How should shadow properties be handled?

Included by default (`IncludeShadowProperties = true`). They are enumerated by `entry.Properties` alongside declared properties and identified by `IProperty.IsShadowProperty()`.

This matters more than it sounds: shadow properties routinely hold foreign keys, tenant discriminators and `CreatedAt`/`UpdatedAt` timestamps. Excluding them would drop exactly the FK changes that explain *why* a row moved between parents. Discriminators and concurrency tokens are excluded by default as noise (`IncludeConcurrencyTokens = false`), both individually configurable.

### Q7. How should owned entities be handled?

EF Core models an owned type as a **separate `IEntityType` with its own `EntityEntry`**, even when table-splitting puts it in the owner's row. Left alone, changing `Order.ShippingAddress.City` produces an audit record for a phantom `Order.ShippingAddress` entity with a synthetic key — technically correct, operationally useless.

Default (`OwnedEntityHandling.NestInOwner`): owned entries are detected with `entry.Metadata.IsOwned()`, walked to their principal via `FindOwnership()`, and **folded into the owner's record** as a nested JSON object under the ownership navigation name:

```json
{ "Id": 42, "Total": 99.50, "ShippingAddress": { "City": "Ahmedabad", "PostalCode": "380015" } }
```

Two edges that must be handled explicitly:

- The owner may be `Unchanged` while the owned entry is `Modified`. The owner still needs a `Modified` audit record — otherwise the change vanishes entirely.
- Owned **collections** (`OwnsMany`) have their own synthetic keys and nest as JSON arrays. The initial scope covers owned references; owned collections are production scope.

`SeparateRecords` and `Ignore` remain available for teams that want the raw behaviour.

**EF Core complex types** (audited since 3.0.0). Unlike owned types, a `ComplexProperty` has no
`EntityEntry` of its own — its values live on the containing entity's entry — so it needs no
folding, but it does need explicit walking: before 3.0.0 a change confined to a complex type was
dropped entirely and the entity looked "Modified with nothing changed". Now complex properties nest
as JSON objects (change paths such as `Address.City` and `Address.Geo.Latitude`), and a
`ComplexCollection` is captured as a JSON array of element snapshots, with the change recorded
against the collection (`Phones`). Masking and ignore rules apply inside complex types —
`[AuditMasked]`/`[AuditIgnore]` on members, and the name lists — and a whole complex property can be
masked or ignored by attribute or by name.

### Q8. Should navigation properties be included in JSON snapshots?

**No.** Scalar properties only — including shadow foreign keys. Owned types are the one exception, and only because they are conceptually part of the entity rather than a relationship.

Four independent reasons: object graphs cycle and will stack-overflow the serializer; touching a navigation on a lazy-loading proxy **issues a database query from inside an interceptor**, which is both a hidden N+1 and a re-entrancy hazard; payload size becomes unbounded; and the related entity's own audit record already carries its state, so including it duplicates data that can then disagree with itself.

Foreign key values fully capture the relationship change, which is what the trail actually needs.

### Q9. How should sensitive properties be excluded?

> **Updated from the original proposal.** Layer 3 was briefly made opt-in
> ([`IMPLEMENTATION-NOTES.md` §5](IMPLEMENTATION-NOTES.md)); 3.0.0 restored it as the default
> (§16 there). See [`SENSITIVE-DATA.md`](SENSITIVE-DATA.md) for the full configuration guide and the
> security implications of what an audit snapshot contains.

Four layers, resolved in this precedence order — first match wins:

1. **Model configuration** (authoritative): `modelBuilder.Entity<User>().Property(u => u.PasswordHash).IsAuditIgnored()`, stored as an EF model annotation. Prefer this mechanism: it works for shadow properties, needs no attributes on domain types, and lives with the rest of the mapping.
2. **Attributes**: `[AuditIgnore]` and `[AuditMasked]`, on a property or a whole type. Convenient for teams that keep configuration on the entity.
3. **Name convention** (on by default): case-insensitive, **word-based** match against `SensitivePropertyNames`, which **starts pre-populated** with `AuditingDefaults.CommonSensitivePropertyNames` (`Password`, `PasswordHash`, `PasswordSalt`, `Token`, `RefreshToken`, `AccessToken`, `Secret`, `ClientSecret`, `ApiKey`, `PrivateKey`, `Ssn`, `SocialSecurityNumber`, `CreditCard`, `CardNumber`, `Cvv`, `Passphrase`, `ConnectionString`). Names split into words at case changes, letter/digit boundaries and `_ - .`; a property is sensitive when consecutive words, joined, equal an entry with separators removed — so `Password` masks `UserPassword` and `password_hash`, `Token` masks `ResetToken`, `ApiKey` masks `APIKey`, while `Lessons` does not match `Ssn`. The reason is that audit rows are immutable: a credential written into one cannot be taken back out. Over-masking is visible and fixable; under-masking is neither. An application exempts an over-masked property by exact name (`o.NonSensitivePropertyNames.Add("TokenCount")` — this does not override `[AuditMasked]`/`IsAuditMasked()`), removes a word it does not consider sensitive (`o.SensitivePropertyNames.Remove("Secret")`, which does not unmask a name another entry still matches), or takes full control with `Clear()`; assigning a new list replaces the defaults, `o.UseCommonSensitivePropertyNames()` re-adds them, and configuration binding adds to them. A name list is still a guess — domain-specific names (`NationalId`, `Salary`, ...) must be added by the application.
4. **Custom policy hook**: `Func<IProperty, SensitivityDecision>` for anything else, e.g. driven by a data-classification annotation.

Default behaviour is **mask, not omit** — emit `"***"`. Omitting makes "the password changed" indistinguishable from "the password did not change", which is precisely the event a security audit needs to see. `SensitiveValueBehavior.Omit` is available where even the existence of the field is sensitive.

For high-sensitivity domains, `AuditCaptureMode.OptIn` inverts the default: nothing is captured unless explicitly marked `[Audited]`. A denylist fails open when someone adds a new column; an allowlist fails closed. Both are offered, and the trade-off is stated plainly.

Decisions are baked into the cached `AuditEntityPlan`, so the cost is paid once per entity type, not per property per save.

### Q10. How should audit records avoid recursively auditing themselves?

Structurally first, defensively second:

1. **The default sink writes through a separate `DbContext` that has no auditing interceptor registered.** The recursion becomes impossible rather than caught. This is the primary mechanism.
2. `AuditEntry` (and anything implementing the `IAuditRecord` marker) is excluded in `AuditEntityPlan` — a cheap type check costing nothing on the hot path.
3. An `AsyncLocal<bool>` re-entrancy guard for the same-context configuration, where the audit rows really do pass back through the interceptor.
4. The interceptor is registered **per `DbContext` type**, never globally — so an application's audit-*reading* context is never accidentally instrumented.

> **As built (3.0.0):** the default sink writes through the audited context, but via EF's
> provider-level `IDatabase.SaveChanges` rather than `SaveChanges()`, so no `SaveChanges` interceptor
> runs for the audit write at all — recursion is again structurally impossible. `AuditSuppressionScope`
> is no longer needed by the sink and remains public for applications that want to suppress auditing.

### Q11. How should transactions work?

This is where the design has to be precise, because the obvious approach is wrong.

EF Core opens an implicit transaction, executes the batch, **commits**, and *then* fires `SavedChanges`. So audit rows written in `SavedChangesAsync` under the default arrangement land in a **separate** transaction from the business write. A crash in between loses the audit row while keeping the data change — silently.

| Strategy | Atomic? | Store-generated keys? | Verdict |
|---|---|---|---|
| A — add `AuditEntry` entries to the same `DbContext` during `SavingChanges` | Yes | **No** — keys unknown pre-save | Rejected: writes `EntityId = 0` for every insert |
| B — write in `SavedChanges` via a separate context, no shared transaction | **No** | Yes | Rejected as a default; acceptable only in `FailOpen` + outbox |
| C — **interceptor opens the transaction in `SavingChanges`** if the caller has none, EF enlists in it, audit rows are written in `SavedChanges` on the same connection and transaction, interceptor commits | **Yes** | **Yes** | **Recommended** |

Under strategy C, if the caller already has an explicit transaction (`Database.BeginTransactionAsync()` or `TransactionScope`), the interceptor detects it, writes into it, and does **not** commit — ownership stays with the caller.

Two constraints that must be documented, not discovered:

- **Execution strategies.** With SQL Server's retrying execution strategy, a manually-opened transaction throws unless the whole unit of work is wrapped in `strategy.ExecuteAsync(...)`. The package detects a retrying strategy and either wraps or throws a clear, actionable exception — never a confusing one from deep inside EF. *As built (3.0.0):* a plain `SaveChanges` throws `AuditingConfigurationException` pointing at `SaveChangesAuditedAsync()` / `SaveChangesAudited()`, which run the save inside the strategy with a transaction and accept changes only after commit, so a retry re-saves and re-audits exactly once. `AuditedBulkOperations` is not wrapped: it needs a non-retrying strategy or a caller-opened transaction inside the strategy.
- **Non-transactional providers.** `Database.BeginTransactionAsync()` is not universally supported. It sits behind `IAuditTransactionStrategy`, so in-memory and non-relational providers degrade to non-atomic writes with a startup warning rather than a runtime crash.

### Q12. What happens if audit record creation fails?

Split by failure kind, because they deserve different answers:

- **Capture/serialization failure for one property** — degrade locally. Emit `"PropertyName": "<serialization-failed>"`, log a warning, keep the rest of the record. One awkward property should not cost the whole audit trail.
- **Persistence failure (the audit INSERT fails)** — governed by `AuditFailureMode`:
  - `FailClosed`: roll the transaction back and rethrow. The business write is undone; the caller gets an error.
  - `FailOpen`: roll back the audit write only, commit the business write, log at `Error`, emit a metric, and hand the records to `IAuditFailureHandler` (file, queue or dead-letter). `FailOpen` **requires** a configured handler — silently dropping audit records is not a supported configuration.

Either way the failure is observable: structured log, `Meter` counter, and an `Activity` event.

### Q13. Should auditing be fail-open or fail-closed?

**Fail-closed by default.** Auditing exists to answer "who changed this" under regulatory or forensic pressure. A missing audit row is a compliance gap that surfaces months later, when nobody can reconstruct what happened; a failed HTTP request surfaces in thirty seconds and gets fixed. Given the choice, take the loud failure.

Fail-open is a legitimate choice — for telemetry-grade auditing at high volume, or where availability genuinely outranks completeness — so it is one explicit option away. But it should be a decision a team makes deliberately, not a default they inherit. Hence `FailOpen` requiring an `IAuditFailureHandler`: you can choose to keep serving requests, but you cannot choose to lose the records quietly.

### Q14. How should current user information be resolved?

Through `ICurrentUserProvider.GetCurrentUser()`, returning `AuditUser?` — a `readonly record struct` of `UserId`, `UserName`, `TenantId`.

**Deliberately synchronous.** It runs on the `SaveChanges` path; an async signature invites implementations that call a user service or hit a database mid-interceptor, which is an N+1 and a re-entrancy hazard. Hosts needing async resolution do it once in middleware and stash the result. The contract is documented as "must be cheap, must not do I/O".

| Host | Provider | Source |
|---|---|---|
| ASP.NET Core | `HttpContextCurrentUserProvider` | `HttpContext.User` claims — configurable types, defaulting to `sub` → `NameIdentifier` → `Name` |
| Workers, message consumers | `AmbientCurrentUserProvider` | `AsyncLocal`, set via `AuditContext.SetUser(...)` at message-handling boundaries |
| Migrations, seeding, jobs | `SystemCurrentUserProvider` | fixed principal, e.g. `system:migrations` |
| Unresolvable | fallback | `null` → `UserId` recorded as `null`, **not** `"anonymous"` — never invent a principal |

The lifetime hazard from §7.4 applies squarely here: the provider is scoped, so the interceptor must be scoped too.

### Q15. How should correlation IDs be generated / resolved?

`ICorrelationIdProvider.GetCorrelationId()`, resolved once per `SaveChanges` and shared by every record in that batch.

ASP.NET Core chain, first hit wins: inbound `X-Correlation-ID` header (configurable, and validated for length and character set, since it is attacker-controlled) → `Activity.Current?.TraceId` → `HttpContext.TraceIdentifier` → newly generated `Guid.CreateVersion7()`.

Core default outside HTTP: `Activity.Current?.TraceId` → ambient `AsyncLocal` → generated.

Preferring `Activity.Current.TraceId` is what makes the audit trail joinable to OpenTelemetry traces. `TraceId` is also stored in its own column, so an audit row can be pivoted straight into the distributed trace that produced it. `CorrelationIdMiddleware` echoes the id on the response and pushes it into the logging scope, so logs, traces and audit rows all carry the same value.

Note that one HTTP request may call `SaveChanges` several times: those become several batches sharing one correlation id, which is exactly the desired grouping.

### Q16. How should bulk operations / ExecuteUpdate / ExecuteDelete be handled?

**Direct answer: they cannot be audited by a `SaveChangesInterceptor`, because they never touch the change tracker and never call `SaveChanges`.** This is the package's most important limitation and it belongs in the README, not a footnote. The same applies to `ExecuteSqlRaw`, stored procedures, and anything touching the database out of band.

The mitigations, in order of what the initial release actually ships:

1. **Audited wrappers** (initial release): `ExecuteUpdateAuditedAsync` / `ExecuteDeleteAuditedAsync` extension methods that project the affected rows' keys and audited values first, run the bulk operation, then write audit records — all inside one transaction. The extra `SELECT` is the honest price of auditing a set-based operation; teams that use bulk operations *because* of performance can measure it and decide.

   Hardened in 3.0.0 so the audit trail cannot diverge from what the DML touched:
   - The `DELETE`/`UPDATE` runs restricted to **exactly the primary keys that were read** (ANDed with the original predicate), in chunks of 500 keys (single-column key) or 50 (composite key). A row inserted or changed by another transaction between the `SELECT` and the DML can never be affected unaudited.
   - If the affected row count differs from the audited count, the new `AuditConcurrencyException` is thrown and nothing is kept — rolled back if the package owns the transaction; the caller must roll back otherwise.
   - The package uses a caller's transaction as found. For strict protection against stale old values, run the operation inside your own `RepeatableRead`/`Serializable` transaction.
   - A targeted row that is tracked **with unsaved edits** is refused with `InvalidOperationException` — old values must be the database's, not in-memory edits. Rows tracked without changes are reloaded from the database before capture.
2. **Roslyn analyzer** (production): flag raw `ExecuteUpdate`/`ExecuteDelete` on audited entity types, with a code fix offering the audited wrapper. This is what actually prevents the gap at scale — documentation does not.
3. **Database-level capture** (production, defence in depth): SQL Server temporal tables, Change Data Capture, or triggers. Provider-specific and outside the package's remit, but the only thing that catches a DBA running an `UPDATE` by hand.

Being explicit about this boundary is worth more than any partial workaround. A package that claims complete auditing and silently misses `ExecuteUpdate` is worse than one that states the limit.

### Q17. How can we minimize performance overhead?

The dominant cost is not serialization — it is re-deciding, on every save, which properties to audit for each entity type. So:

- **Cache the plan per `IEntityType`.** `AuditEntityPlan` (audited property list, key accessors, sensitivity decisions, owned-navigation map) is computed once and stored as an **EF model annotation**, sharing the model cache lifetime. One dictionary lookup per entry thereafter.
- **Early exit, twice.** Return immediately if auditing is disabled; return before allocating anything if no tracked entry is audited. Non-audited saves should be indistinguishable from having no interceptor at all.
- **No reflection at runtime.** All access via `PropertyEntry` / `IProperty.GetGetter()`, which use EF's compiled accessors.
- **Changed properties only, by default.** `ModifiedValueCapture.ChangedOnly` uses `PropertyEntry.IsModified` and always includes the key. On wide tables this is the single biggest reduction in both CPU and stored bytes.
- **One cached `JsonSerializerOptions`.** Constructing `JsonSerializerOptions` per call defeats `System.Text.Json`'s internal caching and is the classic order-of-magnitude mistake.
- **Write JSON directly.** Pooled `Utf8JsonWriter` over an `ArrayBufferWriter<byte>`; no intermediate `Dictionary<string, object?>`, no boxing of value types where a typed writer path exists.
- **One round trip.** Audit inserts go in a single EF batch on the connection already in use.
- **Bound the payload.** `MaxValueLength` truncates oversized values with a marker rather than writing a megabyte `byte[]` into the log.
- **Async throughout**, `CancellationToken` threaded, `ConfigureAwait(false)` everywhere in library code.
- **Optional off-thread sink** (production): `Channel<AuditEntry>` plus a background writer, for fail-open high-throughput cases. It trades atomicity for latency, so it is opt-in and clearly labelled.

Target: under 10% added latency on a representative 10-entity `SaveChanges`, measured with BenchmarkDotNet (production scope) rather than asserted.

### Q18. How can the package support SQL Server initially while remaining provider-independent?

Provider independence here is an *architectural* property, enforced by the reference graph:

- The core references `Microsoft.EntityFrameworkCore` only — **not** `.Relational`, not `.SqlServer`. A provider-specific call would not compile.
- Everything goes through provider-neutral metadata: `IEntityType`, `IProperty`, `IKey`, `EntityEntry`, `PropertyEntry`.
- The `AuditEntry` mapping uses only neutral configuration. The genuinely provider-flavoured parts — JSON column type, table/schema name, index shape — are `AuditOptions.Storage` settings, with an `IAuditModelCustomizer` escape hatch for anything else.
- Transactions sit behind `IAuditTransactionStrategy`, so a provider without transaction support degrades with a warning instead of throwing.
- **Tests run on SQLite in-memory.** That is the enforcement mechanism: if SQL Server coupling ever creeps into the core, the test suite fails. CI (`.github/workflows/ci.yml`) also runs the 13-test SQL Server tier against a SQL Server container on every push and pull request and fails if any test is skipped, so both paths are exercised on every change.

SQL Server 2025's native `json` column type and PostgreSQL's `jsonb` then become a one-line option change, not a fork.

---

## 9. Risks and edge cases

| # | Risk / edge case | Impact | Mitigation |
|---|---|---|---|
| 1 | `ExecuteUpdate` / `ExecuteDelete` / raw SQL bypass the interceptor | **Silent audit gaps** — the highest-severity risk here | Audited wrappers restricted to the keys they read, with an affected-count check (initial release, hardened in 3.0.0), Roslyn analyzer + CDC/temporal tables (production), prominent README warning |
| 2 | `SavedChanges` fires after EF's implicit commit | Audit write is not atomic despite appearing to be | Interceptor owns the transaction (Q11 strategy C) |
| 3 | Store-generated keys unknown pre-save | `EntityId = 0` on every insert | Two-phase capture → finalize |
| 4 | Detached entity marked `Modified` without being loaded | `OldValues == NewValues` — the audit record lies | Document load-then-modify; opt-in `GetDatabaseValuesAsync`; flag untrustworthy originals in metadata |
| 5 | Interceptor registered as singleton, captures scoped user provider | **Every audit row attributed to the wrong user** | Scoped registration via the `(sp, options)` overload; startup guard that detects the misconfiguration |
| 6 | Retrying execution strategy + manual transaction | Runtime exception on the first transient failure | Detect the strategy and throw a clear actionable error; `SaveChangesAuditedAsync()` wraps the save in the strategy (3.0.0) |
| 7 | Owned collections, table splitting | Phantom entities or missing changes | `OwnedEntityHandling.NestInOwner`; owned collections explicitly production scope |
| 8 | TPH / TPT / TPC inheritance | Ambiguous `EntityType` | Store both `IEntityType.Name` and the concrete `ClrTypeName` |
| 9 | Value converters | JSON shows the model value, not the column value | Documented as intentional; model values are what humans read audits for |
| 10 | Large `byte[]` / text columns | Audit table outgrows the data it audits | `MaxValueLength` truncation with a marker; consider omitting blob properties by default |
| 11 | GDPR erasure vs immutable audit | Direct legal conflict | Pseudonymised `UserId`, crypto-shredding, documented retention policy — a decision the adopting team must make explicitly |
| 12 | Concurrency tokens / `rowversion` | Every record shows a spurious change | Excluded by default (`IncludeConcurrencyTokens = false`) |
| 13 | Re-entrancy if the sink shares the context | Infinite recursion | Separate un-instrumented context (primary), type exclusion + `AsyncLocal` guard (backup) |
| 14 | Audit table growth | Unbounded storage, degraded inserts | Monthly partitioning on `OccurredAtUtc`, retention job, cold-storage archive — production scope, but size it before rollout |
| 15 | `DateTime.UtcNow` scattered through the code | Untestable, inconsistent timestamps within one batch | Inject `TimeProvider`; resolve the timestamp **once** per batch |
| 16 | Multi-tenancy | Cross-tenant audit leakage | `TenantId` captured on every record; audit reads must apply the same query filters as business reads |
| 17 | Correlation header is attacker-controlled | Log injection, unbounded values | Validate length and character set before storing |
| 18 | Clock skew / time zones | Unorderable trail across machines | `DateTimeOffset` in UTC everywhere; never local time |
| 19 | Audit schema evolution | Old records unreadable after a format change | `SchemaVersion` column from day one |
| 20 | Exceptions thrown from inside an interceptor | Obscure failures deep in EF | All interceptor paths wrapped; failures routed through the `AuditFailureMode` policy |

---

## 10. Recommended NuGet package structure

```
Simform.Data.Auditing.0.1.0-preview.1.nupkg
├─ lib/net10.0/Simform.Data.Auditing.dll
├─ lib/net10.0/Simform.Data.Auditing.xml       # XML docs (GenerateDocumentationFile)
├─ README.md                                   # rendered on nuget.org
├─ icon.png
└─ [Content_Types].xml
   + Simform.Data.Auditing.0.1.0-preview.1.snupkg   # symbols, SourceLink-enabled

Simform.Data.Auditing.AspNetCore.0.1.0-preview.1.nupkg
├─ lib/net10.0/Simform.Data.Auditing.AspNetCore.dll
├─ dependency: Simform.Data.Auditing [0.1.0-preview.1, )
└─ FrameworkReference: Microsoft.AspNetCore.App   # no transitive package dependencies
```

Packaging decisions already applied in `src/Directory.Build.props`:

- **Central Package Management** — one version per package across the whole solution, no drift.
- **SourceLink via the SDK** — built in since .NET 8, so no `Microsoft.SourceLink.GitHub` package. Referencing it pulled in `Microsoft.Build.Tasks.Git` 8.0.0, which carries a published advisory; dropping it removed a vulnerability and a dependency at once.
- **Symbol packages** (`.snupkg`) and `EmbedUntrackedSources`, for debuggable consumers.
- **Deterministic CI builds** via `ContinuousIntegrationBuild` when `CI=true`.
- **`TreatWarningsAsErrors` + NuGet audit** — this already caught two vulnerable transitive packages during scaffolding, before a line of implementation existed.
- **Versioning**: SemVer 2.0, `0.1.0-preview.N` during initial development, `1.0.0` when the public surface is frozen.
- **Production additions**: `icon.png`, `PackageProjectUrl`/`RepositoryUrl`, package signing, and a public API approval test (`PublicApiAnalyzers`) so breaking changes become build failures.

---

## 11. Initial scope vs production scope

### Initial scope — what this proposal builds once approved

| Area | Included |
|---|---|
| Interception | Two-phase `SaveChangesInterceptor`, sync + async, all `SaveChanges` overloads, full `CancellationToken` flow |
| States | `Added` / `Modified` / `Deleted` with correct old/new semantics |
| Keys | Single and **composite**, shadow keys, canonical `EntityId` + `EntityKeyJson` |
| Properties | Scalars + shadow properties; changed-only capture for `Modified` |
| Owned types | Owned **references**, nested into the owner's snapshot |
| Redaction | Model annotation + attributes + name convention; mask by default |
| Serialization | `System.Text.Json`, cached options, pooled writer, length caps |
| Persistence | `DbContextAuditSink` writing to a separate un-instrumented context |
| Transactions | Strategy C — interceptor owns the transaction when the caller does not |
| Failure policy | `FailClosed` default, `FailOpen` + `IAuditFailureHandler` |
| Identity | `ICurrentUserProvider` / `ICorrelationIdProvider` + ASP.NET Core implementations + correlation middleware |
| Bulk ops | `ExecuteUpdateAuditedAsync` / `ExecuteDeleteAuditedAsync`; limitation documented |
| Demo | SQL Server LocalDB, migrations, CRUD endpoints exercising every hard case above |
| Tests | SQLite in-memory behavioural suite + redaction/serializer unit tests |

### Production scope — deliberately deferred

| Area | Deferred item |
|---|---|
| Bulk ops | Roslyn analyzer with code fix; CDC / temporal-table integration |
| Owned types | Owned **collections** (`OwnsMany`) |
| Storage | Table partitioning, retention and archival jobs; native `json` / `jsonb` columns |
| Immutability | SQL Server ledger tables; INSERT-only database permissions |
| Throughput | `Channel`-based off-thread sink; outbox pattern; alternative sinks (Serilog, Kafka, blob) |
| Observability | `Meter` counters, `ActivitySource` spans, health checks |
| Performance | BenchmarkDotNet suite with regression gates |
| Compliance | Crypto-shredding for GDPR erasure; documented retention policy |
| Querying | `IAuditQueryService` — entity history, user activity, point-in-time reconstruction |
| Semantics | `IAuditActionResolver` for soft deletes; per-entity-type configuration API |
| Packaging | Package signing, public API approval tests, icon and repository metadata |

---

## Open questions for review

1. **Fail-closed as the default** — correct for compliance, but it means an audit-table outage takes the application down with it. Confirm this is the intended trade-off.
2. **Transaction strategy C** — the interceptor opening a transaction the caller did not ask for is the right call for atomicity, but it is a real behavioural change for applications using a retrying execution strategy. Confirm, or default to caller-owned transactions with a startup warning. *(3.0.0: kept strategy C; retrying-strategy contexts call `SaveChangesAuditedAsync()` instead of `SaveChangesAsync()`.)*
3. **Audit storage location** — same database as the business data (atomic, simple), or a separate audit database (isolation, independent retention, but no cross-database atomicity without distributed transactions)?
4. **Mask vs omit** for sensitive values — default is mask (`"***"`), so the *fact* of a password change stays auditable. Confirm.
5. **Opt-out vs opt-in capture** — default is opt-out (audit everything, minus exclusions). High-sensitivity domains may want opt-in as the default instead.
