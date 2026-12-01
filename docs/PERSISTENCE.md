# Audit persistence and transactions

How an audit entry gets from a tracked change into a database row, and what guarantees hold when
something goes wrong.

---

## 1. The storage model

One table, `dbo.AuditEntries`, mapped from `AuditEntry` by
[`AuditEntryConfiguration`](../nuget/Simform.Data.Auditing/Persistence/AuditEntryConfiguration.cs).

| Column | Type (SQL Server) | Null | Why this shape |
|---|---|---|---|
| `Id` | `uniqueidentifier` | no | Primary key, generated in application code (`AuditOptions.IdGeneration`). Ids increase in creation order **in the database's own GUID sort order** — a SQL Server-sequential layout on SQL Server, a monotonic RFC 9562 version 7 GUID elsewhere — so inserts append to the clustered index instead of fragmenting it (see §9), while staying globally unique, so entries can be written from several services without coordination. |
| `TimestampUtc` | `datetimeoffset(7)` | no | **Always UTC**, enforced by a value converter, not by convention (§2). |
| `UserId` | `nvarchar(128)` | yes | Nullable on purpose: an unauthenticated or system change records no user rather than a fabricated one. |
| `UserName` | `nvarchar(256)` | yes | A display name captured at the time of the change, so the trail stays readable after a rename. |
| `TenantId` | `nvarchar(128)` | yes | Multi-tenant isolation; audit reads must filter on it as business reads do. |
| `EntityType` | `nvarchar(256)` | no | The **EF Core entity type name**, which stays correct for owned types and TPH hierarchies where a CLR type alone is ambiguous. |
| `ClrTypeName` | `nvarchar(256)` | yes | The concrete CLR type, which disambiguates a TPH hierarchy. |
| `EntityId` | `nvarchar(256)` | no | The canonical key string (§3). One indexed column that fits every key type. |
| `EntityKeyJson` | `nvarchar(1024)` | yes | The typed key, for composite keys only. |
| `Action` | `tinyint` | no | `1` Added, `2` Modified, `3` Deleted. Explicit, stable values — never renumbered, because they are persisted. |
| `OldValues` | `nvarchar(max)` | yes | JSON. `NULL` for Added. |
| `NewValues` | `nvarchar(max)` | yes | JSON. `NULL` for Deleted. |
| `ChangedColumns` | `nvarchar(max)` | yes | JSON array of the properties that changed. Lets a reader see *what* changed without diffing two documents. |
| `CorrelationId` | `nvarchar(128)` | yes | Groups every entry from one logical request (§5). |
| `TraceId` | `nvarchar(32)` | yes | W3C trace id, so an audit row pivots straight into the distributed trace that produced it. |
| `Source` | `nvarchar(128)` | yes | Which application or service wrote the row. |
| `MetadataJson` | `nvarchar(max)` | yes | Extensible bag, so new context can be added without a schema change. |
| `SchemaVersion` | `int` | no | Record-format version, present from day one so old rows stay readable after the format evolves. |

The JSON columns are deliberately unbounded. A snapshot of a wide entity has no sensible fixed
length, and `AuditOptions.MaxValueLength` already caps each individual *value*, so one oversized blob
cannot make the audit table outgrow the data it audits. Truncation never splits a UTF-16 surrogate
pair, so a cut value is still valid text.

### Extensibility without forking

Three seams, in increasing order of reach:

1. `AuditStorageOptions` — turn index creation off to manage indexes yourself.
2. The `configure` callback on `ApplyAuditingConfiguration` — everything relational: table and
   schema names, column types, index names, check constraints, a native `json`/`jsonb` column type.
3. Subclass `AuditEntryConfiguration` and override `Configure` or `ConfigureIndexes`.

The package's own mapping uses provider-neutral EF Core APIs only. That is what keeps the core free
of `Microsoft.EntityFrameworkCore.Relational` and therefore usable with any provider — and it is why
relational concerns live in a callback that runs in your application, where a provider is present.

---

## 2. Timestamps are UTC by construction

A `datetimeoffset` column will accept any offset. If UTC were merely a convention, anything writing
a row directly could break it — and a trail whose rows carry inconsistent local times cannot be
ordered, which defeats the point of having it.

So `AuditEntryConfiguration` applies a value converter that calls `ToUniversalTime()` on the way in
*and* on the way out:

```csharp
new ValueConverter<DateTimeOffset, DateTimeOffset>(
    value => value.ToUniversalTime(),
    value => value.ToUniversalTime());
```

A caller who writes `2026-06-01T12:00:00+05:30` gets `2026-06-01T06:30:00+00:00` stored. There is a
test for exactly that, writing an entry directly with a non-UTC offset.

`DateTimeOffset` rather than `DateTime` costs two bytes per row and is worth it: a `datetime2` column
loses `DateTimeKind` on the round trip, so a reader cannot tell UTC from local without trusting the
column name. The batch timestamp itself comes from an injected `TimeProvider`, resolved **once per
save**, so every entry in one batch shares an identical timestamp and tests can control the clock.

---

## 3. `EntityId` supports every key type

Primary keys are discovered from EF metadata — `entityType.FindPrimaryKey()` — so no marker
interface, no generic constraint, no reflection, and shadow keys work for free.

Values are rendered invariantly and round-trippably: `Guid` as `"D"`, `DateTime`/`DateTimeOffset` as
round-trip `"O"`, `byte[]` as Base64, everything else via `IFormattable` with
`CultureInfo.InvariantCulture`. Invariant formatting is not a detail — a decimal key rendered with a
localised separator on one machine and a dot on another would produce two index entries for one row.

| Key shape | `EntityId` | `EntityKeyJson` |
|---|---|---|
| `int` | `42` | `NULL` |
| `Guid` | `01a0ec43-e2f3-74da-8dae-aa766bb96a52` | `NULL` |
| `string` | `SKU-ABC` | `NULL` |
| Composite | `TenantId=7\|ItemCode=SKU-1` | `{"TenantId":7,"ItemCode":"SKU-1"}` |

Single keys render bare so the common case stays readable and directly joinable. Composite keys use
`Name=Value` pairs in key order, with `\`, `|` and `=` escaped inside values so the form stays
unambiguous. `EntityKeyJson` carries the typed form for machine consumption.

`EntityKeyJson` ignores the configured JSON naming policy on purpose: it is an identifier that gets
indexed and joined against, so it must render identically every time regardless of how snapshots are
styled.

### Values longer than their column

A key is legal in the business table long before it is too long for `EntityId`: EF maps a string
key to `nvarchar(450)` on SQL Server, and a composite key's `Name=Value|Name=Value` form is longer
than its parts. The same holds for identity values — a name claim, a tenant id, a correlation header.
An insert that overflows a column fails, and fail-closed, that failure rolls the business write back
with it: the entity simply could not be saved.

So every bounded column is **fitted** before the insert, to the maximum length the model declares
(the defaults in §1, or whatever `ApplyAuditingConfiguration(configure: ...)` sets — the limits are
read from the model, so an override is honoured automatically):

| Column | Over-long value is stored as | Full value kept in `MetadataJson` as |
|---|---|---|
| `EntityId`, `EntityType`, `ClrTypeName`, `UserId`, `UserName`, `TenantId`, `CorrelationId`, `TraceId`, `Source` | the first *n* − 66 characters, then `#~`, then the 64-hex-digit SHA-256 of the whole value | `full{Column}` — `fullEntityId`, `fullUserName`, … |
| `EntityKeyJson` | `NULL` (it may be mapped to a native JSON type, which a hashed prefix would not satisfy) | `fullEntityKeyJson` |

The fitted form is deterministic — the same key always maps to the same stored `EntityId` — so an
entity's history stays together, a long correlation id still groups its request, and the lookup
helpers (`ForEntity<T>(db, key)`) apply the same rule to find it. A surrogate pair is never split.
Values that fit are stored exactly as before and add nothing to the metadata.

---

## 4. How entries are persisted

The interceptor captures in two phases, because neither phase alone has all the information —
original values only exist before the batch runs, and store-generated keys only exist after it.

```
SaveChangesAsync
   │
   ├─ SavingChangesAsync ──── PHASE 1 ────────────────────────────────
   │     ensure a transaction is open (§6)
   │     resolve user + correlation id + timestamp, once for the batch
   │     read OriginalValues for Modified and Deleted
   │     capture the key for Deleted (its entry detaches after the save)
   │
   ├─ EF executes the batch ─────────────────────────────────────────
   │     identity keys, defaults, computed columns and row versions
   │     are materialised back onto the tracked entities
   │
   └─ SavedChangesAsync ───── PHASE 2 ────────────────────────────────
         read CurrentValues, now that store-generated values exist
         render EntityId — resolvable for the first time on inserts
         serialize snapshots to JSON
         IAuditSink.WriteAsync(...)
         commit, if this interceptor opened the transaction
```

Without the split, an inserted row's audit entry would record `EntityId = 0`.

### The default sink

`DbContextAuditSink` adds the entries to the **same `DbContext`** that is being audited and hands
exactly those entries to EF's provider-level `IDatabase.SaveChanges(IList<IUpdateEntry>)`, inside the
same transaction — then detaches them again, whatever the outcome. It does **not** call a nested
`SaveChanges()` (it did before 3.0.0).

Using the same context is what makes the audit write land in the already-open transaction with no
second connection, no distributed transaction, and no dependency on relational APIs. Writing through
`IDatabase` rather than `SaveChanges()` is what keeps the write to *only* the audit rows:

- A nested `SaveChanges()` saves everything the context tracks. With
  `SaveChanges(acceptAllChangesOnSuccess: false)` that re-ran the business changes; from
  `AuditedBulkOperations` it persisted any unrelated pending edits — unaudited. Neither happens now.
- No `SaveChanges` interceptor runs for the audit write, so recursion is impossible by construction
  (`AuditEntry` is also excluded when its plan is built). `AuditSuppressionScope` is no longer needed
  by the sink; it remains public for applications that want to suppress auditing themselves.
- Audit rows are not left tracked. A row left `Added` after a failure would otherwise be inserted by
  the application's next `SaveChanges`, recording a change that never happened.

Reaching the update entry behind an `EntityEntry` uses an EF Core internal API (`EF1001`), so the
package's EF Core dependency is bounded to `[10.0.12, 11.0.0)` and must be re-verified on each EF
major version; CI also runs the suite against the newest EF Core 10 patch.

Replace it with `AddDataAuditing(...).WithSink<T>()` to write somewhere else — a separate audit
database, a queue, a file. Note what that costs before doing it: a sink on a different connection
gives up single-transaction atomicity (§6) unless you accept a distributed transaction.

---

## 5. Correlation

`ICorrelationIdProvider` is called **once per `SaveChanges`**, and every entry in that batch shares
the value. Under ASP.NET Core the chain is: `Activity.Current` trace id → `HttpContext.TraceIdentifier`
→ a generated version 7 GUID, with the inbound `X-Correlation-ID` header first in line only when
`TrustInboundCorrelationHeader` is `true` (default `false`). A trace id continued from an inbound
`traceparent` is used only when `TrustInboundTraceParent` is `true` (default `false`); otherwise that
request gets a generated GUID as its correlation id, and the trace id is kept in `TraceId`.

One request that calls `SaveChanges` three times produces three batches sharing one correlation id,
which is the grouping you want: `WHERE CorrelationId = @id` returns everything that request changed,
across every entity type, in one query — served by `IX_AuditEntries_Correlation`.

The inbound header is attacker-controlled, which is why it is ignored by default: a well-formed value
is still caller-chosen, so a caller could reuse another request's id and appear in its correlation
group. The same is true of `traceparent`: ASP.NET Core continues it into `Activity.Current`, so its
trace id is just as caller-chosen, and it is not adopted as the correlation id by default either. The
raw trace id is still stored in `TraceId`, so audit rows remain joinable to the distributed trace
(`WHERE TraceId = @traceId`). Behind a gateway that sets the header and strips it from client
requests, set `AspNetCoreAuditOptions.TrustInboundCorrelationHeader = true` (and, for trace context
the gateway controls, `TrustInboundTraceParent = true`);
the value is then length- and character-checked before being stored, so a caller sending rubbish gets
a generated id instead of injecting it into an indexed column and into logs.

---

## 6. Transactions

This is where the obvious implementation is wrong, so it is worth being precise.

**EF Core opens an implicit transaction, executes the batch, commits, and only then raises
`SavedChanges`.** An audit row written at that point is in a *different* transaction from the change
it describes. A crash in between loses the audit row and keeps the data change — silently, which is
the worst way to lose it.

`DefaultAuditTransactionStrategy` therefore ensures a transaction is open during
**`SavingChanges`**, before EF starts, so EF enlists in it and it is still open during
`SavedChanges`:

| Situation | What happens | Who commits |
|---|---|---|
| Caller has an explicit transaction | Write into it, do not commit | The caller |
| Ambient `TransactionScope` | Write into it, do not commit | The caller |
| No transaction | The interceptor opens one | The interceptor, after the sink writes |
| Provider has no transaction support | Degrade, log a warning once | Nobody — atomicity is not guaranteed, and the log says so |

When the audit write fails under `FailClosed` inside a caller-owned transaction, the business rows are
already in that transaction. With `AuditOptions.RollBackCallerTransactionOnFailure` (default `true`)
the package rolls the caller's transaction back — including earlier work in it — before throwing
`AuditWriteException`, so a caller that catches the exception and commits cannot keep un-audited rows:
the commit throws instead (a `TransactionScope` is doomed and throws `TransactionAbortedException`).
Audited bulk operations do the same. With the option off, the exception message says the transaction
was not rolled back, and the caller must roll it back.

So the business write and its audit entries commit together or not at all.

**The interceptor-owned transaction is released on every exit path.** Before 3.0.0 two paths leaked
it: a `DbUpdateConcurrencyException` (EF raises only `ThrowingConcurrencyException` and the
`DbContext.SaveChangesFailed` *event* there, not the `SaveChangesFailed` interceptor method), and a
cancellation (EF raises `SaveChangesCanceled`, not `SaveChangesFailed`). The leaked transaction then
looked caller-owned, so the next save on the same context silently never committed. It is now
released from `SaveChangesFailed`, `SaveChangesCanceled`, a per-save subscription to the
`DbContext.SaveChangesFailed` event, and — as a backstop — at the start of the next save if a stale
buffer is still present. `ThrowingConcurrencyException` is deliberately not used: another interceptor
may suppress the exception and let the save continue. Rollbacks on failure paths use
`CancellationToken.None` and never mask the original exception.

### Two constraints worth knowing before you hit them

**Retrying execution strategies.** With SQL Server's `EnableRetryOnFailure`, a manually-opened
transaction is rejected unless the whole unit of work is wrapped. A plain `SaveChanges` on such a
context is detected up front and throws `AuditingConfigurationException` with the fix in the message,
rather than letting a confusing error surface from inside EF on the first transient failure.

The fix for the common case is `SaveChangesAuditedAsync()` / `SaveChangesAudited()` (namespace
`Microsoft.EntityFrameworkCore`):

```csharp
await db.SaveChangesAuditedAsync(cancellationToken: ct);
```

It runs inside the execution strategy with a transaction, calling
`SaveChanges(acceptAllChangesOnSuccess: false)` and `AcceptAllChanges()` only after the commit, so a
retried attempt saves — and audits — the same changes again, exactly once. When the strategy does
not retry, or a transaction is already open, it is a plain `SaveChanges`.

For a unit of work spanning several saves, wrap it yourself:

```csharp
var strategy = db.Database.CreateExecutionStrategy();
await strategy.ExecuteAsync(async () =>
{
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    // ... work ...
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
});
```

**Set-based operations.** `ExecuteUpdate`, `ExecuteDelete` and raw SQL never reach `SaveChanges`, so
the auditing interceptor never sees them. Use `AuditedBulkOperations`, which wraps the read, the operation and the
audit write in one transaction. It reads the affected keys, then works in chunks of up to 500 rows
(fewer for wide rows): load the chunk's old values, write, re-read new values for an update, write
the chunk's audit records, release the rows — so memory is bounded by the chunk, not the operation.

Each write statement (50 rows) is restricted to the keys that were read, ANDed with your predicate,
**and** to the values that were read for each row — the concurrency tokens if the entity has any,
otherwise every audited scalar column. Matching on values is what makes the old values exact
without relying on isolation level: a row another transaction removed *or changed* since it was
read no longer matches, the affected count differs from the audited count, and
`AuditConcurrencyException` is thrown with nothing kept — rolled back if the package owns the
transaction; roll back yourself otherwise. A record can therefore never describe a value the row did
not hold, nor attribute another session's change to this caller. Changes confined to an owned or
complex part of the row are covered when the entity has a concurrency token; a `rowversion` column
is the simplest way to cover everything. `AuditOptions.BulkOperationMaxRows` caps how many rows one
call may affect (checked after the keys are read, before anything is written).

A targeted row tracked with unsaved edits is refused (`InvalidOperationException`); rows tracked
without changes are reloaded before capture and stay tracked, current, afterwards.
`AuditedBulkOperations` is not wrapped by `SaveChangesAuditedAsync`: on a retrying strategy, call it
inside `strategy.ExecuteAsync(...)` with a transaction you open, or it throws
`AuditingConfigurationException`.

---

## 7. When the audit write fails

Governed by `AuditOptions.FailureMode`.

**`FailClosed` (default).** Roll back and rethrow `AuditWriteException`. The business write is undone
with it. This is the right default because a missing audit row is a compliance gap that surfaces
months later, when nobody can reconstruct what happened, whereas a failed request surfaces in
seconds and gets fixed.

By the time the audit write fails, EF has already accepted the business changes into the change
tracker. So on this path — and on any path where the transaction is not committed after EF has
accepted the changes — the package detaches the entries EF accepted, so the context no longer claims
data the database does not hold, and detaches any audit rows a sink left tracked, so a later
`SaveChanges` cannot write audit records for a change that never happened. Entries still in their
pre-save state (`acceptAllChangesOnSuccess: false`) are left pending. Even so, **discard the
`DbContext` after an `AuditWriteException`** rather than reusing it.

**`FailOpen`.** Detach the failed entries, **commit the business write**, log at `Error`, and hand
the entries to `IAuditFailureHandler`. Note the deliberate asymmetry: fail-open commits rather than
rolls back, because rolling back the interceptor-owned transaction would take the business write down
with the audit write — the exact opposite of what fail-open means.

If the **commit itself** throws — not just the audit write — the records are handed to
`IAuditFailureHandler` too, because the commit outcome may be unknown (a dropped connection, say), and
the commit exception is then rethrown. Before 3.0.0 the handler was never called on that path.

A synchronous `SaveChanges` calls the handler's `OnAuditFailed(records, failure)`. Its default
implementation runs `OnAuditFailedAsync` on the thread pool and waits, so a handler that awaits
without `ConfigureAwait(false)` cannot deadlock a caller with a `SynchronizationContext` (WPF,
WinForms, classic ASP.NET). Override it when the handler has a genuinely synchronous path.

**An exception from the handler never reaches the caller.** The business write has already
committed when the handler runs; telling the caller "the save failed" for committed data invites a
retry that duplicates it. The handler's exception is logged instead — `Critical`, event id 1107,
with the record count and correlation id but not the record contents — and the save returns
normally. The handler is called with `CancellationToken.None` for the same reason: the caller's
token cannot un-commit anything. Alert on event 1107; it means records were lost.

`FailOpen` **requires** a registered `IAuditFailureHandler`; the pipeline refuses to start without
one. Choosing to keep serving requests when the audit store is unavailable is a legitimate
engineering trade-off. Choosing to lose the records quietly is not, so they must have somewhere to
go.

Serialization failures are handled separately and locally: one property that cannot be rendered
becomes `"<serialization-failed>"` in the snapshot rather than costing the whole entry.

---

## 8. Immutability

Four layers, each stopping something the one before it does not.

| Layer | Mechanism | Stops |
|---|---|---|
| Type | `AuditEntry` is sealed with init-only properties | Code that did not mean to |
| EF | `AuditImmutabilityInterceptor` throws on a `Modified` or `Deleted` entry, and on an `Added` one that application code created (the pipeline's own writes are marked; import tooling can opt in with `AuditSuppressionScope`); `AuditSetBasedWriteGuard` (a query interceptor, attached by `AddDataAuditing(sp)`) throws `AuditEntryImmutableException` for `ExecuteUpdate`/`ExecuteDelete` targeting `AuditEntry`, including a projection over a query that reads it | Tracked edits — a stray `Update`, a cascade delete — hand-made records that would pass for genuine ones, and set-based cleanup written against the model |
| Schema | `ISJSON` check constraints on every JSON column | Malformed JSON, whatever wrote it |
| Database | `DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP` for a runtime principal that is not a database owner — see [`sql/audit-immutability.sql`](sql/audit-immutability.sql) | Raw SQL (`ExecuteSql`), other tools and applications, a compromised application, a query window |

Only the fourth is real security; the first three stop accidents. The EF layer cannot see raw SQL or
anything that does not go through an audited `DbContext`, so **apply the database grants in
production** — they are the only control for those paths. They hold only for a runtime principal
that is **not** `db_owner` (or `db_ddladmin`, or able to create and impersonate users): such a
principal can `TRUNCATE` the table, which needs `ALTER` rather than `DELETE`, or impersonate a fresh
`db_owner` user and delete everything. Run migrations under a separate login; the script refuses an
unsafe runtime principal and verifies the result as that principal. The script also documents the
stronger options — an `INSTEAD OF` trigger, SQL Server 2022 append-only ledger tables, a separate
database — with the trade-off each carries. Ledger tables have to be chosen before the first
migration, because a table cannot be converted afterwards.

---

## 9. Indexes

Four indexes, one per question the trail is actually asked.

| Index | Columns | Answers |
|---|---|---|
| `IX_AuditEntries_Entity` | `EntityType, EntityId, TimestampUtc` | "What happened to this record?" — the dominant read. The timestamp sorts the history without a sort operator. |
| `IX_AuditEntries_User` | `UserId, TimestampUtc` | "What did this user do?" Composite rather than `UserId` alone: a leading-column lookup is served just as well, and the result comes back newest-first for free. |
| `IX_AuditEntries_Correlation` | `CorrelationId` | "What did this request change?" |
| `IX_AuditEntries_Timestamp` | `TimestampUtc` | Retention sweeps, partition switching, time-range reporting. |

The clustered primary key keeps inserts appending rather than scattering, which matters because this
table is write-heavy and read-rarely — but only because the ids increase **in the database's own GUID
order**, which differs between databases. SQL Server sorts a `uniqueidentifier` by bytes 10-15
first; those bytes are random in a version 7 GUID, and in testing a clustered key on version 7 ids
was 99% fragmented after 3,000 inserts, with `ORDER BY Id` matching insertion order for none of
them. `AuditOptions.IdGeneration = Automatic` (the default) therefore uses a SQL Server-sequential
layout on the SQL Server provider (the same one EF Core's `SequentialGuidValueGenerator` uses) and
monotonic version 7 GUIDs elsewhere. Pin a scheme explicitly if one database is read by tools that
expect the other.

Turn them off with `new AuditStorageOptions { CreateIndexes = false }` if you would rather manage
them yourself — for example to make them filtered, columnstore, or partition-aligned.

### Growth

Audit tables outgrow the data they audit. Sized during initial development, deferred to production: monthly
partitioning on `TimestampUtc`, a retention job, and archival to cold storage. `ChangedOnly`
capture — the default for modified entities — is the single biggest reduction in stored bytes on
wide tables, because an update to one column stores one column rather than forty.

---

## 10. Migrations

The audit table is part of your model, so it appears in your migrations like any other table:

```bash
dotnet ef migrations add AddAuditing --project MyApp
dotnet ef database update --project MyApp
```

`ApplyAuditingConfiguration()` in `OnModelCreating` is what puts it there. Nothing is created at
runtime, and nothing is created behind your back: the schema is reviewable in the generated migration
before it reaches a database.

After the first migration, apply
[`sql/audit-immutability.sql`](sql/audit-immutability.sql) to add the database-level guarantees that
EF cannot express.

Verified against SQL Server Express — table, all four indexes, all five check constraints, and the
column types in §1 — by `docs/IMPLEMENTATION-NOTES.md`.
