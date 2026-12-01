# Simform.Data.Auditing 4.0.0 — release notes

4.0.0 is the first nuget.org release since **2.0.0**: it also ships everything built as 3.0.0 and
3.1.0, which were never published. If you are upgrading from 2.0.0, read **Breaking changes** first.

Requires EF Core `[10.0.12, 11.0.0)` on .NET 10. **No database schema change** from 2.0.0: the
`AuditEntries` table and its indexes are unchanged.

## Required production step

Apply [`docs/sql/audit-immutability.sql`](sql/audit-immutability.sql) to every production database
before going live. It denies `UPDATE`, `DELETE`, `ALTER` and `TAKE OWNERSHIP` on the audit table for
the application's runtime principal, then verifies the result. Run the application under a login that
is **not** `db_owner` (the script refuses one), and apply migrations with a separate login. The EF
layer cannot stop raw SQL or other clients from changing audit rows; only these grants can, or an
append-only ledger table.

## Breaking changes

| Since | Change | What to do |
|---|---|---|
| 3.0.0 | Common secret names (`Password`, `Token`, `ApiKey`, `Secret`, `Pin`, `Otp`, `SecurityStamp`, …) are **masked by default**, matched by word (`UserPassword`, `ResetToken`, `client_secret`). ASP.NET Core Identity token values and Data Protection keys are masked too. | Check your audit rows. Use `AuditOptions.NonSensitivePropertyNames` for a name that is masked but should not be. |
| 4.0.0 | A `SaveChanges` interceptor registered **after** `AddDataAuditing(sp)` is refused with `AuditingConfigurationException` on the first save. | Call `AddInterceptors(...)` before `AddDataAuditing(sp)`, and move `SaveChanges` interceptors out of `OnConfiguring`. Run one save in your smoke tests. |
| 4.0.0 | `AspNetCoreAuditOptions.TrustInboundCorrelationHeader` now defaults to **`false`**. Correlation comes from the W3C trace, then the request's trace identifier. | Set it to `true` only behind a gateway that sets the header and strips it from client requests. |
| 4.0.0 | A trace continued from an inbound **`traceparent`** is no longer adopted as the correlation id (new `AspNetCoreAuditOptions.TrustInboundTraceParent`, default `false`). Such a request gets a generated correlation id; the trace id is still stored in `TraceId`. Server-started traces are unchanged. | To group by distributed trace, query `TraceId`. Set `TrustInboundTraceParent = true` only when every caller is trusted to propagate trace context (for example behind a gateway that regenerates `traceparent`). |
| 4.0.0 | Under `FailClosed`, an audit failure inside a transaction **the caller owns** now rolls that transaction back (new `AuditOptions.RollBackCallerTransactionOnFailure`, default `true`), including earlier work in it. Committing it afterwards throws. Audited bulk operations behave the same. | Start a new transaction to retry after `AuditWriteException`. Set the option to `false` only if your code always rolls back itself. |
| 4.0.0 | On SQL Server, `AuditEntry.Id` values are **SQL Server-sequential** GUIDs rather than version 7 GUIDs (`AuditOptions.IdGeneration = Automatic`). Other providers get monotonic version 7 GUIDs. | Nothing, unless a tool relies on ids being version 7: pin `IdGeneration = Version7`. Sort by `TimestampUtc` when you need time order. |
| 4.0.0 | An audited bulk `ExecuteUpdateAsync` whose setters assign a **primary-key** property is refused with `InvalidOperationException` before anything runs. | Change keys through `SaveChanges`, which audits the old row as Deleted and the new one as Added. |

## Fixes and improvements since 2.0.0

**Audit completeness and accuracy**
- Audited bulk operations (`AuditedBulkOperations`) match rows on the values they read, run in
  bounded chunks in one transaction, and throw `AuditConcurrencyException` if another session changed
  a targeted row in between. Records never describe a value the row did not hold.
  `AuditOptions.BulkOperationMaxRows` caps rows per call.
- Bulk operations accept `AsNoTracking()` sources, including entities with shadow foreign keys.
- A save suppressed by an earlier interceptor writes no audit records.
- Primitive collections (`List<string>`, `int[]`, …) are recorded as JSON arrays. `MaxValueLength`
  bounds the whole array, with a marker giving the real item count.
- Over-long keys, user names and correlation ids are fitted to their columns instead of failing the
  write. `byte[]` truncation carries a `…[truncated](N bytes)` marker.
- Non-finite numbers are recorded as `"NaN"` / `"Infinity"` instead of failing the save.

**Failure handling**
- Fail-closed rolls the business write back on any record-building or audit-write failure
  (`AuditWriteException`). The transaction is released on every exit path, including cancellation.
  This now holds inside a caller-owned transaction too: a caller that catches the exception and
  commits can no longer keep un-audited rows.
- Fail-open: an exception thrown by your `IAuditFailureHandler` no longer fails a save that has
  already committed. It is logged at **Critical, event id 1107**, and the handler receives
  `CancellationToken.None`. **Alert on event 1107**: it means audit records were lost.
- A stale audit transaction is logged at Warning, event id 1108. A save run under
  `AuditSuppressionScope` logs Warning 1106.

**Configuration and safety**
- Options are validated at startup (`ValidateOnStart`).
- Pooled contexts and singleton factories are checked at configuration time.
- Hand-made `AuditEntry` inserts and `ExecuteUpdate`/`ExecuteDelete` on audit rows are refused.
- New lookups: `ForEntity` and `ForEntityType`.
- `SaveChangesAuditedAsync` supports retrying execution strategies.

## Known limitations

- **Database-side cascade deletes are not audited.** Dependents the database removes by
  `ON DELETE CASCADE` never pass through EF. Use `DeleteBehavior.ClientCascade` and load the
  dependents when their removal must be audited (see the README).
- **Raw `ExecuteUpdate`/`ExecuteDelete`/SQL is not audited.** Use `AuditedBulkOperations` instead.

## Verification

- 291 tests pass against SQL Server 2022 (269 on SQLite, plus 22 SQL Server integration tests).
- CI passes on the pinned and the newest EF Core 10.
- The external demo was run end to end against the packed package.

Full detail: [`docs/IMPLEMENTATION-NOTES.md`](IMPLEMENTATION-NOTES.md) §16–§21.
