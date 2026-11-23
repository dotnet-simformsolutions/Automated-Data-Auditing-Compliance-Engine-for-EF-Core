# Implementation notes

Where the built code deviates from [ARCHITECTURE.md](ARCHITECTURE.md), and why. Everything not
listed here was built as proposed.

---

## 1. The audit sink writes through the audited context, not a separate one

**Proposed:** the default sink writes through a separate `DbContext` with no auditing interceptor,
sharing the connection and transaction.

**Built:** the sink adds the audit rows to the *same* `DbContext` and calls `SaveChangesAsync` again,
inside an `AuditSuppressionScope`.

> **Superseded in 3.0.0 — see §16.** The sink still writes through the same context, but no longer
> through a nested `SaveChanges()`: it hands exactly the audit entries to EF's provider-level
> `IDatabase.SaveChanges`, because a nested save also re-ran or persisted whatever else the context
> was tracking. The description below is the original reasoning for the same-context approach, which
> still holds.

**Why it changed.** Sharing a connection and transaction between two contexts requires
`Database.GetDbConnection()` and `Database.UseTransaction()` — both defined in
`Microsoft.EntityFrameworkCore.Relational`. Referencing that package to get them would have broken
the provider-independence rule the whole design rests on, for a benefit the same-context approach
already provides.

Using the same context is better on the merits, not just cheaper:

- the nested save enlists in the open transaction automatically, so atomicity is free;
- there is no second connection, so no connection-pool pressure and no distributed transaction;
- it needs nothing outside `Microsoft.EntityFrameworkCore`.

Recursion is prevented by the same two mechanisms as proposed, with their priority swapped: the
structural one is now that `AuditEntry` is excluded when its plan is built (so even an unguarded
save produces nothing), and the `AsyncLocal` suppression scope is the second layer. Both are in
place and both are tested.

**Cost:** the application's `DbContext` must map `AuditEntry`, via
`modelBuilder.ApplyAuditingConfiguration()`. That was already required for the migration.

---

## 2. Relational mapping moved from options to a callback

**Proposed:** `AuditStorageOptions` carries `TableName`, `SchemaName` and `JsonColumnType`, applied
by `ApplyAuditingConfiguration`.

**Built:** `AuditStorageOptions` carries only `CreateIndexes`. Table names, schemas, column types and
index names are supplied through a callback:

```csharp
modelBuilder.ApplyAuditingConfiguration(configure: audit =>
{
    audit.ToTable("AuditRecords", "dbo");
    audit.Property(a => a.OldValues).HasColumnType("nvarchar(max)");
});
```

**Why it changed.** `ToTable`, `HasColumnType` and `HasDatabaseName` are relational APIs. The core
package cannot call them without the dependency it is defined by not having. Two alternatives were
rejected: writing raw `"Relational:TableName"` annotation strings, which couples to EF internals more
tightly than a package reference would, and keeping the options as properties the core silently
cannot honour, which is worse than not offering them.

The callback runs in the application, where a provider is always present, so nothing is lost — and
the options object no longer promises anything it cannot deliver. The demo uses it to produce exactly
the `dbo.AuditRecords` schema in the proposal.

---

## 3. `ExecuteUpdate` uses EF Core 10's new setters API

**Proposed:** `ExecuteUpdateAuditedAsync` taking
`Expression<Func<SetPropertyCalls<T>, SetPropertyCalls<T>>>`.

**Built:** `AuditedBulkOperations.ExecuteUpdateAsync` taking `Action<UpdateSettersBuilder<T>>`.

**Why it changed.** EF Core 10 replaced the expression-based overload with a builder-based one. The
proposal was written against the EF Core 7–9 signature.

Two smaller shape changes came with it:

- These are instance methods on a DI-resolved `AuditedBulkOperations` rather than extension methods.
  The audited path needs the plan cache, the user and correlation providers, the sink and the
  transaction strategy; threading all of that through an extension method would have meant either an
  `IServiceProvider` parameter or service-location, both worse than constructor injection.
- `ExecuteUpdateAsync` re-reads the affected rows to get their new values, because a set-based
  update leaves tracked instances stale. Originally that was one reload per affected row; since
  3.0.0 (§17, AUD-007) the rows are re-read in key chunks — 500 keys, or 50 for composite keys — so a
  200-row update costs 2 `SELECT`s instead of 201. Rows the caller was already tracking are still
  reloaded in place, one by one, so the caller's instances stay current. `ExecuteDeleteAsync` has no
  such cost.

---

## 4. Storage model refinements

Made while focusing on persistence, after the architecture was approved:

- **`OccurredAtUtc` renamed to `TimestampUtc`**, and the table is now `dbo.AuditEntries` rather than
  `dbo.AuditRecords`, so the entity and the table agree. This resolves the asymmetry flagged when
  `AuditRecord` was renamed to `AuditEntry`.
- **UTC is now enforced, not assumed.** A value converter normalises `TimestampUtc` on write and on
  read. A `datetimeoffset` column accepts any offset, so without it "UTC" was a convention any
  direct writer could break — and a trail carrying mixed local times cannot be ordered.
- **Mapping extracted to `AuditEntryConfiguration`**, a real `IEntityTypeConfiguration<AuditEntry>`
  that an application can apply directly, subclass, or pick up via
  `ApplyConfigurationsFromAssembly`. `ApplyAuditingConfiguration` now delegates to it.
- **Every column is declared explicitly**, including the unbounded JSON ones. Previously they were
  left to convention; declaring them states the intent and makes the configuration testable against
  a bare `ModelBuilder`, which has no provider conventions to fall back on.
- **`ISJSON` check constraints** on all five JSON columns, so validity is a property of the table
  rather than a promise of the write path.
- **`docs/sql/audit-immutability.sql`** ships the database-level append-only grants.

### Correction

The first draft of that script contained `DENY UPDATE, DELETE ON dbo.AuditEntries TO db_datawriter`.
SQL Server rejects it — permissions cannot be granted or denied on fixed database roles. The script
now denies on the application principal instead, which is also the stronger form, because a DENY on
a principal beats a GRANT inherited from any role.

## 5. `SensitivePropertyNames` now defaults to empty

> **Superseded in 3.0.0 — see §16.** `SensitivePropertyNames` once again starts pre-populated with
> `AuditingDefaults.CommonSensitivePropertyNames`, and `UseCommonSensitivePropertyNames()` is an
> extension on `AuditOptions` that re-adds them after the list is cleared or replaced. This section
> is kept as the record of why the default was briefly empty.

**Proposed** (`ARCHITECTURE.md`, design question 9): the name-based sensitivity convention was a
"default-on safety net" — a curated list of common secret names (`Password`, `PasswordHash`,
`RefreshToken`, and so on) matched automatically, with model configuration and attributes taking
precedence over it.

**Built:** `AuditOptions.SensitivePropertyNames` now defaults to an **empty list**. Nothing is masked
by name unless the application explicitly configures a name — either by listing it directly, or with
one call to the new `AuditingDefaults.UseCommonSensitivePropertyNames()`, which adds the same curated
list the proposal described, on request rather than automatically.

**Why it changed.** A later requirement stated the constraint directly: the package "must NOT blindly
exclude properties based only on property names unless explicitly configured." That is a materially
different default-security posture from what was proposed and approved, and the reasoning for it is
sound on its own terms, not just as an instruction to follow: a name-based default is a guess about
what "sensitive" means in a given domain, and an incorrect guess fails in the direction that is
hardest to notice — a property is silently absent from the audit trail, with no error and nothing in
a log, because its name happened to collide with an entry on a list nobody in the application ever
saw. Requiring an explicit decision, even a one-line one, keeps "what does this audit trail protect"
answerable by pointing at configuration someone actually wrote.

This is documented in full, including the mechanism-by-mechanism configuration guide and the two
places the redaction pipeline deliberately does not reach (a sensitive primary key's `EntityId`;
`IAuditMetadataEnricher` output), in [`SENSITIVE-DATA.md`](SENSITIVE-DATA.md).

**Cost:** `Simform.Data.Auditing.Demo.Api`'s `UserAccount.RefreshToken` relied entirely on the old
default. It now needs `options.UseCommonSensitivePropertyNames()` in `Program.cs` — which is exactly
the demonstration `SENSITIVE-DATA.md` asks for, so the demo now shows all three routes into masking
(model configuration on `PasswordHash`, the `[AuditMasked]` attribute on `RecoveryCode`, and the
opt-in name list covering `RefreshToken`) side by side on one entity.

## 6. A genuinely external consumer demo

Not a deviation from the proposal — `samples/Simform.Data.Auditing.Demo.Api` already existed and
still serves its original purpose (exercising every hard case named in the architecture). This is an
addition: [`external-demo/Simform.Data.Auditing.ExternalDemo.Api`](../external-demo/Simform.Data.Auditing.ExternalDemo.Api),
a **separate solution** that consumes both packages purely through `PackageReference`, from a local
folder feed built by packing the repository's own `src/` projects.

The point of building it as a genuinely separate solution — its own `.sln`, its own
`Directory.Build.props`/`Directory.Packages.props` (so it does not inherit central package
management or the main repo's `TreatWarningsAsErrors`), its own `nuget.config` — rather than another
folder under `samples/`, is that it is the only part of this repository that cannot compile against
the package's source. It only ever sees what actually shipped inside the `.nupkg`. That distinction
is what caught the one real surprise below.

**Swashbuckle.AspNetCore 10.2.3 pulls `Microsoft.OpenApi` 3.x**, which flattened the namespace:
`OpenApiInfo` now lives in `Microsoft.OpenApi`, not `Microsoft.OpenApi.Models`. The `Microsoft.
OpenApi.Models` namespace used in most existing Swashbuckle documentation and examples no longer
resolves against this version. Worth noting because it is exactly the kind of transitive-dependency
surprise a `ProjectReference`-only test matrix would never surface — nothing in `samples/` or the
package itself touches Swashbuckle.

Domain deliberately kept simple (`Department`/`Employee`, single-column integer keys, no owned
types, no composite keys) — the elaborate hard-case coverage already lives in `samples/`; this
project's job is to demonstrate that integration is this easy for an application that has none of
those complications, and to prove the package as actually packaged is installable and correct.

## 7. A real-SQL-Server integration tier, alongside the SQLite unit tier

Every test up to this point ran on SQLite in-memory — deliberately, since that is what enforces the
provider-independence claim: if relational coupling ever crept into the core, the SQLite tier would
stop compiling or stop passing. But SQLite is not the production target, and a few claims are only
fully proven against the real thing.

[`tests/.../Integration/SqlServer/`](../tests/Simform.Data.Auditing.Tests/Integration/SqlServer)
re-runs the required minimum test categories — create/update/delete shape, multi-entity correlation
grouping, current-user capture, `[AuditIgnore]`, configured ignored entities, composite keys, no
authenticated user, self-audit exclusion, cancellation, and both fail-closed and fail-open transaction
behaviour — against a local SQL Server instance (by default `(localdb)\MSSQLLocalDB`, overridable
with the `SIMFORM_AUDITING_TEST_SQLSERVER` environment variable), on a dedicated database
(`SimformAuditingIntegrationTests`) that no demo application touches.

Three design choices worth recording:

- **`[SqlServerFact]` skips cleanly, with a stated reason, when no server is reachable** (checked
  once via a 3-second-timeout connection attempt, cached for the run). Verified directly: pointing
  `SIMFORM_AUDITING_TEST_SQLSERVER` at a nonexistent host skips all 13 tests in 24 ms rather than
  hanging or failing the build. The suite stays portable to a machine or CI runner with no SQL Server
  installed, while running for real everywhere one is present — including here.
- **One database, shared across the whole collection**, created once and dropped once
  (`IAsyncLifetime` on a collection fixture, `DisableParallelization = true` so tests run
  sequentially against it). Creating and dropping a full SQL Server database per test would be slow
  for no benefit; instead every test gets its own version-7-GUID correlation id from
  `SqlServerAuditingTestHost` and filters to it, so tests never observe each other's rows despite
  sharing a database.
- **Schema via `EnsureCreatedAsync`, not migrations.** This tier exists to prove interceptor
  behaviour against a real engine, not to re-verify the migration path — that is already covered,
  twice, by `samples/` and `external-demo/`.

Confirmed the teardown actually leaves no trace: after a full run, `SimformAuditingIntegrationTests`
does not appear in `sys.databases`.

## 8. Packaging: version finalized, a real dependency-list bug found and fixed

Preparing the package for actual `dotnet pack` distribution surfaced one real defect, not just
metadata additions.

**Version dropped its `-preview.1` suffix.** `0.1.0-preview.1` → **`0.1.0`** — a stated requirement
("Initial version: 0.1.0"), and a real one: `external-demo/`'s `PackageReference` versions were
updated to match and re-verified against the repacked build (§ below).

**`CentralPackageTransitivePinningEnabled` was leaking two unwanted dependencies into the core
package's nuspec.** With it on, `Microsoft.Extensions.Configuration` and
`.Configuration.Binder` appeared as top-level `<dependency>` entries in
`Simform.Data.Auditing.nuspec` — despite the core `.csproj` never referencing either package
directly; both are already covered transitively through `Microsoft.Extensions.Options.
ConfigurationExtensions`. This is a known interaction: CPM's transitive pinning works by injecting
pin entries for every resolved transitive package, and `dotnet pack` does not distinguish "pinned
for version consistency" from "genuinely a direct dependency" when building the nuspec's dependency
list.

The setting bought nothing this repository actually needed — every package version already comes
from the shared `$(EfCoreVersion)`/`$(ExtensionsVersion)` MSBuild properties uniformly, so there was
no cross-project version drift for it to guard against. Turned off
(`Directory.Packages.props`); confirmed the nuspec dropped back to exactly the five packages the
`.csproj` declares, and the full 122-test suite still passes with it off.

**Added `LICENSE` at the repository root**, packed into both `.nupkg`s alongside the
`PackageLicenseExpression`, with its first line stating plainly that it is a placeholder, not
Simform's finalized choice — see [`PACKAGING.md`](PACKAGING.md) §2.

**Set explicit `RepositoryUrl`/`PackageProjectUrl`/`RepositoryType`**, rather than relying on
`PublishRepositoryUrl` to auto-detect them from source control. Worth recording why that auto-detect
route would not have worked: an earlier pass in this session ran a stray `git init -q` as a
throwaway step and never removed it, so this directory is — incidentally, not deliberately — an
empty, remote-less local git repository (no commits, no remote). `PublishRepositoryUrl` reads a
*remote* URL; with none configured, it would have produced no repository metadata at all. Setting
the two properties explicitly, as clearly-labelled placeholders pointing at a repository that does
not exist yet, was the more honest fix than leaving the metadata empty or hoping the accidental git
state would resolve to something meaningful.

The full runbook — exact commands for build, test, pack, local feed creation, source registration,
install, update and content inspection, plus the complete end-to-end verification against
`external-demo/` on the repacked `0.1.0` build — is [`PACKAGING.md`](PACKAGING.md).

## 9. Pre-publish verification: two real findings, neither hypothetical

Running the full ten-point pre-publish checklist against the actual packed artifacts — not assuming
prior packaging work already covered it — surfaced two genuine problems.

**Local absolute file paths were embedded in the shipped DLL and PDB.** `Simform.Data.Auditing.dll`'s
debug directory and `Simform.Data.Auditing.pdb` both contained this development machine's literal
path, `<repo-root>\src\Simform.Data.Auditing\...`. `src/Directory.Build.props` already had the fix
wired (`ContinuousIntegrationBuild` conditional on `$(CI) == 'true'`) but nothing had ever actually
built with `CI=true` set — every pack in this repository so far, including the ones re-verified
end-to-end against `external-demo/` and SQL Server, had been a local, non-deterministic build.
Confirmed directly, before and after: `dotnet pack -c Release` alone embeds the path; `CI=true dotnet
pack -c Release` does not. Every command in [`PUBLISHING.md`](PUBLISHING.md) and the
publish-relevant parts of [`PACKAGING.md`](PACKAGING.md) now sets it.

**Both package READMEs were stale enough to actively mislead a reader.** They predated the
`AuditRecord` → `AuditEntry` rename (§ above) and linked to `docs/ARCHITECTURE.md` — a path that
resolves inside this repository checkout and nowhere else, so it would 404 for anyone reading the
README on the nuget.org package page, which is the only place most people would ever see it.
Rewritten to be self-contained: a working quick-start snippet using current type and method names,
and a link to the repository rather than a relative path with no meaning outside this tree.

Full checklist results, both findings' before/after, and everything explanatory (the NuGet.org
publishing workflow, secure API key handling, `dotnet nuget push`, and how `external-demo/` moves
from the local feed to the published package once that happens) are in
[`PUBLISHING.md`](PUBLISHING.md). Nothing has been pushed to nuget.org.

## 10. Published — with two real failures fixed along the way, not a clean first run

`Simform.Data.Auditing` 0.1.0 and `Simform.Data.Auditing.AspNetCore` 0.1.0 are live on nuget.org,
published via [`.github/workflows/publish.yml`](../.github/workflows/publish.yml) using NuGet
Trusted Publishing (OIDC — no API key ever stored). At the time the repository was private, under
the original maintainer's personal GitHub account, and the package was pushed to a personal
nuget.org account; the repository has since moved to `https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core`,
and package ownership must be transferred to the Simform organization account on nuget.org (see
[`PUBLISHING.md`](PUBLISHING.md)). Confirmed via the push step's
own log: `Your package was pushed.` for all four artifacts (both `.nupkg`s, both matching `.snupkg`
symbol packages).

It took three runs, not one, and both failures were genuine — caught by actually running the
workflow rather than assuming a correctly-written YAML file would work against a real, separately
configured nuget.org policy.

**Run 1 failed at the OIDC login step**: `Environment mismatch for policy
'Simform.Data.Auditing-GitHub-Publish': expected 'staging', actual ''`. The nuget.org trusted
publishing policy has an **Environment: staging** restriction that was not visible in the policy
form screenshot reviewed before the workflow was written — it must have been set when the policy was
actually saved. Fixed by adding `environment: staging` to the job in `publish.yml`, which GitHub
Actions includes in the OIDC token's claims.

**Run 2 failed at the push step itself**: `403 (The specified API key is invalid, has expired, or
does not have permission to access the specified package.)` — on `Simform.Data.Auditing.AspNetCore`,
before the core package was even attempted. The OIDC exchange had succeeded (a temporary key was
issued), so this was a scope problem, not an auth problem. Confirmed directly from a screenshot of
the saved policy: **Scopes** correctly allowed "push new packages and package versions," but the
**Glob Patterns and Packages** field was the literal string `Simform.Data.Auditing` with no wildcard
— it matched that one package ID exactly and excluded `.AspNetCore` entirely. Fixed on nuget.org by
changing the glob to `Simform.Data.Auditing*`.

**Neither failed run pushed anything.** `dotnet nuget push` on a glob stops at the first failure, and
both failures happened before any HTTP `PUT` to the package endpoint completed successfully — the
`.nupkg`s from those two runs never reached nuget.org. Only run 3, after both fixes, actually
published.

One more note for the next release: a successful `Your package was pushed.` does not mean the
package is public yet. nuget.org holds every newly-pushed package as **Unlisted** — visible only in
the account dashboard, `404` on the CDN, the package page and the registration index `dotnet
restore` itself queries — until an automated validation scan clears it. For this first-ever publish
of both `Simform.Data.Auditing` and `Simform.Data.Auditing.AspNetCore`, that took roughly 20–25
minutes; a routine version bump to an already-established package ID would likely clear faster.
Confirmed both moved from Unlisted to Published in the dashboard, and every public endpoint
returning `200` afterward.

## 11. Version bumped 0.1.0 → 1.0.0

At the user's request. Two things worth recording, both stated at the time rather than silently
acted on: nuget.org does not support renaming or overwriting a published version — `0.1.0` stays
published permanently (unlistable, never deletable), so this is a new `1.0.0` release alongside it,
not a rename in any literal sense. And semver-wise, `1.0.0` conventionally signals a stable,
API-frozen release, which is a stronger claim than this package's other unresolved placeholders
(license, private repository visibility, no `PublicApiAnalyzers` yet) fully back. Flagged once; the
user's call stands.

`VersionPrefix` in `src/Directory.Build.props` → `1.0.0`; `external-demo/`'s `PackageReference`s
updated to match. Full rebuild, both test tiers (122/122, unchanged), repack, and a fresh nuspec
inspection — all re-run rather than assumed to still hold, same discipline as every other version
change in this file. Also re-ran the complete `external-demo/` Create/Update/Delete walkthrough
against the freshly packed `1.0.0` build via the local feed before touching any documentation that
claims it works — see [`PACKAGING.md` §4](PACKAGING.md) for the fresh results and
[`PUBLISHING.md`](PUBLISHING.md)'s "Re-verified for 1.0.0" for the full checklist re-run, including
one false-positive worth naming: the shipped DLLs legitimately contained the original maintainer's
GitHub account name as part of the then-real `RepositoryUrl` assembly metadata, which matches a "look for the developer's name" grep
pattern without being a leak — confirmed by reading the actual matched text, not just trusting the
grep's yes/no.

`1.0.0` is built, tested and packed as of this entry. **Not yet pushed to nuget.org** — publishing
it is a separate, explicit step, same as every previous publish in this document.

## 12. The two packages merged into one, on review — `Simform.Data.Auditing.AspNetCore` retired

A reviewer suggested collapsing the two-package split into a single `Simform.Data.Auditing`
package. This reverses a requirement stated at the very start of this project — *"The auditing
package must NOT depend directly on ASP.NET Core if that can reasonably be avoided"* — so the
trade-off was laid out plainly before touching any code, not just implemented on request:

- **What merging gives up.** The core package now carries an unconditional `FrameworkReference` to
  `Microsoft.AspNetCore.App`. NuGet has no way to make a `FrameworkReference` conditional per
  consumer, so every installer gets it — a console tool, a Worker Service, an isolated-mode Azure
  Function, none of which reference ASP.NET Core today, would now pull in a framework they never
  use just to get the base interceptor. This is exactly the coupling the split existed to prevent,
  and the `AmbientCurrentUserProvider`/`AuditContext` mechanism built specifically for those
  non-web hosts (see `IDENTITY.md`) is still present but now sits inside a package that assumes web
  hosting regardless.
- **What merging gains.** One `dotnet add package` instead of two, one version number, one nuget.org
  listing. For a team where every real consumer is an ASP.NET Core web API, the provider-independence
  the split bought may not be worth the extra package.

The user's decision, after that trade-off was stated: merge. Proceeding with the full request.

### What changed

- **Files moved**, not rewritten: `AspNetCoreAuditOptions.cs`, `AspNetCoreAuditingExtensions.cs`,
  `CorrelationIdMiddleware.cs`, `HttpContextProviders.cs` moved from
  `src/Simform.Data.Auditing.AspNetCore/` into `src/Simform.Data.Auditing/AspNetCore/`, keeping the
  `Simform.Data.Auditing.AspNetCore` **namespace** unchanged. Existing consumer code
  (`using Simform.Data.Auditing.AspNetCore;`, `AddDataAuditingForAspNetCore(...)`) needed zero
  changes — only the `.csproj` reference changed, from two `PackageReference`s to one.
- **`src/Simform.Data.Auditing.AspNetCore/` project removed** from the solution and the repository;
  `Simform.Data.Auditing.slnx` updated.
- **A real, unplanned simplification fell out of this.** Adding the `FrameworkReference` made
  NuGet's package-pruning check (`NU1510`) flag the core project's four
  `Microsoft.Extensions.DependencyInjection.Abstractions`/`Logging.Abstractions`/`Options`/
  `Options.ConfigurationExtensions` references as redundant — `Microsoft.AspNetCore.App`'s shared
  framework already supplies those exact assemblies. Removed all four; the core package now
  declares exactly one `PackageReference` (`Microsoft.EntityFrameworkCore`) plus the one
  `FrameworkReference`. This was not something anyone asked for — the build simply refused to
  proceed under `TreatWarningsAsErrors` until it was fixed, which is the whole point of running
  with that setting on.
- **`samples/`, `tests/`** had their `ProjectReference` to the old AspNetCore project removed;
  neither needed any other change — `AddDataAuditingForAspNetCore` is an extension method on
  `IServiceCollection` and resolves the same way it always did.
- **`external-demo/`**'s two `PackageReference`s collapsed to one
  (`Simform.Data.Auditing` `2.0.0`). Verified with the same discipline as every prior version
  change: clean restore against the freshly packed `2.0.0` build, clean build with zero source
  changes required beyond the `.csproj` edit, then the full Create/Update/Delete walkthrough
  re-run against real SQL Server — `HttpContextCurrentUserProvider`, `CorrelationIdMiddleware` and
  correlation grouping all confirmed still working, now resolving from one package instead of two.
- **Version: `1.0.0` → `2.0.0`.** A major bump, not a minor one — even though nothing was removed
  from the public API, the dependency *footprint* changed in a way an existing `1.0.0` consumer on
  a non-web host would not expect if they updated within the same major version.

### The already-published `Simform.Data.Auditing.AspNetCore` package

NuGet has no delete, only unlist (see `PUBLISHING.md` §11). `Simform.Data.Auditing.AspNetCore`
`0.1.0` and `1.0.0` stay resolvable to anyone already depending on them; no further versions will
be published from it. Unlisting it is a manual step on the nuget.org dashboard (**Manage
Packages → Simform.Data.Auditing.AspNetCore → Edit → Unlist**) — not something achievable through
the existing OIDC publish workflow, which is scoped to pushing new versions, not modifying listing
state on an existing one.

### Published

`2.0.0` pushed cleanly via the same OIDC workflow, confirmed from the log
(`Your package was pushed.` for both the `.nupkg` and `.snupkg`), and cleared nuget.org's
Unlisted → Published validation window the same way `0.1.0` and `1.0.0` did before it. See
`PUBLISHING.md`'s "Published" section for the confirmation. Like every earlier version, it was
published from a personal nuget.org account and its metadata points at the original personal
repository URL — nuget.org metadata cannot be changed after publishing, and package ownership must
be transferred to the Simform organization account.

## 13. Folder rename and `samples/` removal (no code or version change)

Two changes, requested together, neither affecting the package's public surface or version:

### Folder rename

- **`src/` → `nuget/`**, **`external-demo/` → `Demo/`**. `docs/` was left as-is; `tests/` was left
  as-is (not mentioned in the request).
- Both were plain `git mv`s, so history follows the files. `external-demo/` → `Demo/` initially
  failed with a file-lock error (`Permission denied` / `Device or resource busy`) — first a lingering
  `MSBuild.exe` process, then Visual Studio (`devenv.exe`) itself had the `external-demo` solution
  open, which on Windows holds a handle on the directory even though every file inside it can be
  renamed individually. Resolved by closing Visual Studio rather than force-killing it, to avoid
  losing unrelated unsaved work.
- **Fixed as a result** (all path-agnostic mechanisms were left alone and needed no change):
  `Simform.Data.Auditing.slnx`'s two `<Project Path>` entries, and the `ProjectReference` in
  `tests/Simform.Data.Auditing.Tests.csproj`. `nuget/Directory.Build.props`'s
  `$([MSBuild]::GetPathOfFileAbove(...))` import and `Demo/nuget.config`'s `../artifacts` source are
  both relative/discovery-based and needed no change.
- Re-verified after the rename: clean `dotnet build` and `dotnet test` (122/122) on the main
  solution, and a clean `dotnet pack` → `dotnet restore` → `dotnet build` of `Demo/` against the
  freshly packed `2.0.0` `.nupkg` from the local feed.

### `samples/Simform.Data.Auditing.Demo.Api/` removed

This was the in-repo, `ProjectReference`-based demo used during development to manually exercise
named hard cases (composite keys, owned types, store-generated keys, sensitive-property masking,
set-based operations, excluded types). By this point every one of those cases is also asserted by
the automated suite (`ChangeStateTests`, `SensitivePropertyTests`, `ModelShapeTests`,
`FailureAndTransactionTests`, etc.), so `samples/` was no longer the only, or the most rigorous,
proof of any of them — it was a manually-run surface duplicating what `tests/` already asserts.
`Demo/` does not replace it for exploring edge cases (it is deliberately an ordinary HR app, not an
edge-case gallery); the honest trade-off, stated before removal, was that seeing a specific hard
case happen live over HTTP is no longer possible in this repository, only its assertion in the test
suite.

Removed: the project folder, its `<Folder Name="/samples/">` entry in `Simform.Data.Auditing.slnx`,
and the two `PackageVersion` entries in root `Directory.Packages.props`
(`Microsoft.EntityFrameworkCore.Design`, `Microsoft.AspNetCore.OpenApi`) that only it used —
confirmed unused elsewhere by grep before removal. `Microsoft.EntityFrameworkCore.SqlServer` stayed,
since `tests/` also references it for the SQL Server integration tier.

## 14. One README, not two

There were two READMEs with overlapping but different content: the repository-root `README.md`
(repo layout, build/test/pack commands, design-doc index) and a separate
`nuget/Simform.Data.Auditing/README.md` (the one actually packed into the `.nupkg` and rendered on
the nuget.org package page). Neither, on its own, walked a new consumer through the full sequence of
adding the package to their own solution — install, register, attach the interceptor, wire
correlation, map the table, and the two steps that were missing entirely: adding/applying the EF
Core migration for `AuditEntry`, and querying the trail back out afterward.

Rather than write that workflow twice and risk the two copies drifting (or missing the point of
having two files by making them identical), the per-project README was deleted and
`nuget/Directory.Build.props` now packs the repository-root `README.md` directly
(`<None Include="$(MSBuildThisFileDirectory)../README.md" ... />` in place of the old
project-local `README.md` include). One file, read by both GitHub (repo homepage) and nuget.org
(package page) — confirmed identical with a `diff` between the working tree and the unzipped
`.nupkg` contents after packing.

**The constraint this runs into, and how it's handled:** a link that is relative on GitHub — like
`docs/ARCHITECTURE.md` — renders correctly when GitHub shows the file in place, but 404s from the
nuget.org page, which serves only what was packed into the archive, not the rest of the repository.
This is the same class of bug found and fixed once already, at `1.0.0` (§9/§10): the package README
at the time linked to `docs/ARCHITECTURE.md` with a relative path and 404'd for anyone reading it on
nuget.org. The fix generalizes here rather than needing to be rediscovered: every internal link in
the merged README — to `docs/*.md`, source folders, `Directory.Packages.props`, `nuget.config`,
`.github/workflows/publish.yml` — is now an absolute `https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/...`
URL (originally pointing at the personal repository; updated when the repository moved to the
Simform organization) rather than a repo-relative path, so it resolves the same way regardless of where the file is
being read from. Verified by extracting every markdown link target from the merged file and
confirming none of them are relative.

The document is structured for the resulting dual audience: "Using this package in your own
solution" through "Configuration" comes first, for someone who found this on nuget.org and wants to
know how to consume the package; "About this repository" — solution layout, commands, build
conventions, the design-doc index — comes after, for someone working on the package itself.

## 15. `Demo/`'s `Employee.Salary` masked

A genuine gap, not a package bug: the demo application never actually exercised
`IsAuditMasked()` on a field of its own. Every masking example in the READMEs uses an illustrative
`User.PasswordHash` that doesn't exist anywhere in `Demo/`'s HR domain, so `Employee.Salary` — real
compensation data — was audited in plain text the whole time. The "Verified against SQL Server"
table above, from the original demo build, records this directly: *"both old and new `Salary`
present"* was correct and expected **then**, because nothing had asked for it to be masked yet.

Fixed in `Demo/Simform.Data.Auditing.ExternalDemo.Api/Data/HrDbContext.cs`:
`entity.Property(e => e.Salary).IsAuditMasked()`, alongside the existing `Salary` mapping in
`OnModelCreating`. This is model configuration in the consuming application, not a change to the
package — masking of a domain field like `Salary` is opt-in per property by design (see
`SENSITIVE-DATA.md`; the name-based defaults added in 3.0.0 cover credentials, not `Salary`), so the package itself
needed no change; `Demo/` simply wasn't using a capability it already had. `Email`, `FirstName` and
`LastName` were deliberately left unmasked: they identify who the row is about, which the audit
trail needs to stay useful for, and none of them is a secret the way a salary figure is.

Verified live against SQL Server, replacing the earlier curl walkthrough's assumptions with an
actual run: created a department and an employee (`Salary: 75000`), then updated the salary to
`82000`, then read the correlation id back via `GET /api/audits`.

| Check | Result |
|---|---|
| Added entry's `NewValues` | `Salary` reads `"***"`; `Email`, `FirstName`, `LastName`, `EmployeeNumber` all present in plain text |
| Modified entry's `OldValues`/`NewValues` | Both read `Salary":"***"` — the fact that it changed is still visible via `ChangedColumns: ["Salary","UpdatedAt"]`, but neither figure is recoverable from the audit row |
| Unmasked fields | `Email`/names still exactly as sent, in both records — masking is per-property, not a global demo setting |

## 16. 3.0.0 — correctness fixes before going public

A review ahead of making the repository public found one unsafe default and several paths where the
audit trail, the transaction or the change tracker could end up disagreeing with the database.
**Version: `2.0.0` → `3.0.0`** — a major bump, because the masking default changed (item 1): an
existing consumer upgrading would see values masked that were captured in clear before.

1. **Masking is safe by default.**
   **Proposed** (§5): `SensitivePropertyNames` empty until configured.
   **Built:** it starts pre-populated with `AuditingDefaults.CommonSensitivePropertyNames` —
   `Password`, `PasswordHash`, `PasswordSalt`, `Token`, `RefreshToken`, `AccessToken`, `Secret`,
   `ClientSecret`, `ApiKey`, `PrivateKey`, `Ssn`, `SocialSecurityNumber`, `CreditCard`, `CardNumber`,
   `Cvv` (later also `Passphrase`, `ConnectionString`). Since §17 (AUD-001) entries match by word,
   not exact name, so removing an entry (`o.SensitivePropertyNames.Remove("Secret")`) only stops that
   word matching; a specific over-masked property is exempted with `o.NonSensitivePropertyNames`.
   Take full control with `Clear()`. Assigning a new list replaces the defaults; `o.UseCommonSensitivePropertyNames()`
   re-adds them. Configuration binding adds to the defaults.
   **Why:** audit rows are immutable, so a leaked credential cannot be removed. Over-masking is
   visible and fixable; under-masking is neither. §5's argument — a name list is a guess about the
   domain — still holds, which is why the list stays editable and domain-specific names must still be
   added; but the cost of a wrong guess is not symmetric, and the default should fail on the
   recoverable side.

2. **The default sink no longer calls a nested `SaveChanges()`.**
   **Proposed** (§1): add the rows to the audited context and save again inside an
   `AuditSuppressionScope`.
   **Built:** `DbContextAuditSink` adds the rows and hands exactly those entries to EF's
   provider-level `IDatabase.SaveChanges(IList<IUpdateEntry>)` in the same transaction, then detaches
   them whatever the outcome.
   **Why:** a nested save writes everything the context tracks. With
   `SaveChanges(acceptAllChangesOnSuccess: false)` it re-ran the business changes; from
   `AuditedBulkOperations` it persisted unrelated pending edits, unaudited. Now neither happens, no
   `SaveChanges` interceptor runs for the audit write, and audit rows are not left tracked.
   `AuditSuppressionScope` is no longer needed by the sink and remains public for applications.
   **Cost:** reaching the update entry behind an `EntityEntry` uses an EF internal API (`EF1001`),
   so the sink is pinned to EF Core 10 and must be re-verified on each EF major version.

3. **The interceptor-owned transaction is released on every exit path.**
   **Before:** only the `SaveChangesFailed` interceptor method released it. A
   `DbUpdateConcurrencyException` raises only `ThrowingConcurrencyException` and the
   `DbContext.SaveChangesFailed` event; a cancellation raises `SaveChangesCanceled`. Both leaked the
   transaction, and because it then looked caller-owned, the next save on the same context silently
   never committed.
   **Built:** released from `SaveChangesFailed`, `SaveChangesCanceled`, a per-save subscription to
   the `DbContext.SaveChangesFailed` event, and a backstop that releases any stale buffer at the start
   of the next save. `ThrowingConcurrencyException` is deliberately not used — another interceptor
   may suppress the exception, and the save then continues. Rollbacks on failure paths use
   `CancellationToken.None` and never mask the original exception.

4. **Fail-open covers a failed commit.**
   **Before:** if the COMMIT threw (rather than the audit write), `IAuditFailureHandler` was never
   called. **Built:** the records are handed to the handler — the commit outcome may be unknown, e.g.
   a dropped connection — and the commit exception is rethrown.

5. **The change tracker no longer claims data the database does not hold.**
   **Built:** under fail-closed, and on any path where the transaction is not committed after EF has
   accepted the changes, the accepted entries are detached, and any audit rows a sink left tracked
   are detached so a later `SaveChanges` cannot write audit records for a change that never
   happened. Entries still in their pre-save state (`acceptAllChangesOnSuccess: false`) are left
   pending. Recommendation, documented in [`PERSISTENCE.md`](PERSISTENCE.md) §7: discard the
   `DbContext` after an `AuditWriteException`.

6. **EF Core complex types are audited.**
   **Before:** a change confined to a complex type was dropped entirely — the entity looked
   "Modified with nothing changed" and produced no record.
   **Built:** `ComplexProperty` members nest as JSON objects, with change paths such as
   `Address.City` and `Address.Geo.Latitude`; a `ComplexCollection` is a JSON array of element
   snapshots, with the change recorded as the collection name (`Phones`). `[AuditMasked]`/
   `[AuditIgnore]` on members and the name lists apply inside complex types, and a whole complex
   property can be masked or ignored by attribute or by name.

7. **`AuditedBulkOperations` cannot diverge from what it audited.**
   **Built:**
   - the `DELETE`/`UPDATE` runs restricted to exactly the primary keys it read (ANDed with the
     original predicate), in chunks of 500 (single-column key) or 50 (composite key), so a row
     inserted or changed by another transaction between the `SELECT` and the DML can never be
     affected unaudited;
   - if the affected count differs from the audited count, the new `AuditConcurrencyException` is
     thrown and nothing is kept — rolled back if the package owns the transaction, the caller must
     roll back otherwise;
   - a caller's transaction is used as found; for strict protection against stale old values, run
     inside your own `RepeatableRead`/`Serializable` transaction;
   - a targeted row tracked with unsaved edits is refused with `InvalidOperationException` (old
     values must be the database's, not in-memory edits); rows already tracked without changes are
     reloaded from the database before capture.

8. **Machine-specific defaults removed.** The SQL Server integration tier and `Demo/` both default
   to `(localdb)\MSSQLLocalDB`; the tests remain overridable via `SIMFORM_AUDITING_TEST_SQLSERVER`.

9. **Build: `System.Security.Cryptography.Pkcs` pinned to `10.0.13` for the test project.**
   `Microsoft.Data.SqlClient` 6.1.x pulled the vulnerable `9.0.11`; with warnings-as-errors and NuGet
   audit on, restore failed. Pinning the patched version was the smallest fix.

10. **Registration methods renamed to describe what they do, not who wrote them.**
    `AddSimformAuditing` is now `AddDataAuditing` (on both `IServiceCollection` and
    `DbContextOptionsBuilder`), and `AddSimformAuditingForAspNetCore` is now
    `AddDataAuditingForAspNetCore`. The old names remain as `[Obsolete]` aliases hidden from
    IntelliSense, so upgrading from 2.x produces a warning that names the replacement rather than a
    broken build; they will be removed in a future major version. The package and namespace,
    `Simform.Data.Auditing`, are the product name and are unchanged. So are the model annotation
    keys (`Simform:Auditing:*`), because they are written into consumers' migration snapshots and
    renaming them would generate spurious migrations.

Test suite after these changes: **143 tests** — 130 on SQLite in-memory, 13 SQL Server integration.
(See §17 for the count after the review fixes.)

## Verified against SQL Server

A local SQL Server Express instance, database `SimformAuditingDemo`, Windows authentication. Migration
`InitialCreate` applied, demo API exercised over HTTP, audit table inspected directly:

| Check | Result |
|---|---|
| Records written | 8 Added, 4 Modified, 2 Deleted |
| Indexes created | `PK_AuditEntries` + the four from the proposal (named at the time of this pass; the table was `AuditRecords` before the rename recorded in §4) |
| Store-generated identity key on insert | recorded as `1`, `2`, `3` — not `0` |
| Composite key | `OrderId=…\|LineNumber=2` plus `{"OrderId":"…","LineNumber":2}` |
| Owned-only change with an unchanged owner | audited against the owner, `ChangedColumns` = `["ShippingAddress.City","ShippingAddress.Line1","ShippingAddress.PostalCode"]` |
| Shadow property | `CreatedAtUtc` present in the snapshot |
| Sensitive values | `PasswordHash`, `RefreshToken`, `RecoveryCode` all `"***"`; zero rows contain a plaintext secret |
| `[AuditIgnore]` type | zero `SessionPing` records |
| Self-auditing | zero `AuditEntry` records |
| Per-request user attribution | three requests, three users, each attributed correctly |
| Raw `ExecuteUpdate` | produced no audit record, as documented |
| Audited bulk update and delete | one record each, tagged `{"bulkOperation":true}` |
| Timestamps at a non-UTC offset | 0 rows — the converter holds |
| Invalid JSON in a JSON column | 0 rows — check constraints hold |
| Added rows with old values / Deleted rows with new values | 0 and 0 |
| Append-only grants | `UPDATE` denied, `DELETE` denied, `INSERT` allowed, verified under `EXECUTE AS` |

The per-request user attribution result is the one worth dwelling on: it is the direct evidence that
the scoped interceptor registration works. Had the interceptor been registered as a singleton — the
common mistake this package's API is shaped to prevent — all three requests would have been
attributed to the first user.

### `external-demo/`, consumed purely via `PackageReference`

Same instance, database `SimformAuditingExternalDemo`. `dotnet restore` resolved
`Simform.Data.Auditing`/`.AspNetCore` from the local folder feed as ordinary packages — the build
never touched `src/`.

| Check | Result |
|---|---|
| Create Employee | `Added` entry, `OldValues` null, `NewValues` populated |
| Update Employee | `Modified` entry, `ChangedColumns = ["Salary","UpdatedAt"]`, both old and new `Salary` present |
| Delete Employee | `Deleted` entry, full `OldValues`, `NewValues` null |
| Batch-create 3 employees, 1 request | 3 `Added` entries, all sharing one `CorrelationId` |
| Two requests, two `X-Dev-User` values | each request's entries attributed to the correct simulated user |
| `GET /api/audits/Employee/1` | 3 entries (Added, Modified, Deleted), correct order |
| `GET /swagger/v1/swagger.json` | `200 OK` |
| Tables created | `Departments`, `Employees`, `AuditEntries`, `__EFMigrationsHistory` — nothing else |
| Rows by action, full run | 5 Added, 1 Modified, 1 Deleted |

## 17. 3.0.0 review fixes

A second review of the unreleased `3.0.0` raised findings `AUD-001` to `AUD-013`. Eleven are fixed
below. **Version unchanged: `3.0.0`, still unreleased** — the masking default was already the
reason for the major bump, and word matching (AUD-001) widens the same change.

1. **AUD-001 — Sensitive names match by word, not exact name.** `SensitiveNameMatcher` splits a
   name at case changes, letter/digit boundaries and `_ - .`; a property is sensitive when
   consecutive words, joined, equal an entry with separators removed. `Password` now masks
   `UserPassword` and `password_hash`, `Token` masks `ResetToken`, `ApiKey` masks `StripeApiKey` and
   `APIKey`, `Secret` masks `client_secret`; `Lessons` still does not match `Ssn`. New
   `AuditOptions.NonSensitivePropertyNames` (exact, case-insensitive, empty by default) exempts
   over-masked names such as `TokenCount`; it does not override `[AuditMasked]`/`IsAuditMasked()`.
   Consequence: removing `"RefreshToken"` no longer unmasks `RefreshToken`, because `"Token"` still
   matches — use `NonSensitivePropertyNames`. Defaults gained `Passphrase` and `ConnectionString`.
2. **AUD-002 — Set-based writes to the audit table are refused.** `AuditSetBasedWriteGuard`, a
   stateless singleton `IQueryExpressionInterceptor` attached by `AddDataAuditing(sp)` next to the
   two existing interceptors, throws `AuditEntryImmutableException` for `ExecuteUpdate`/
   `ExecuteDelete` whose target is `AuditEntry`, or a projection over a query reading it. Raw SQL
   (`ExecuteSql`), other tools and other applications are not covered: the grants in
   [`sql/audit-immutability.sql`](sql/audit-immutability.sql) are the control for those, and are now
   a required production step ([`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md)).
3. **AUD-004 — Options are validated at startup.** `AuditOptionsValidator` and
   `AspNetCoreAuditOptionsValidator`, registered with `ValidateOnStart`, reject `MaxValueLength`
   below `AuditOptions.MinimumMaxValueLength` (16), a null `MaskText` or name list, undefined enum
   values, an empty `CorrelationHeader` and a non-positive `MaxCorrelationIdLength`, with
   `OptionsValidationException` at host start (or first resolution without a host). Under
   fail-closed, a bad value would otherwise have become a write outage on the first save.
4. **AUD-005 — CI runs the whole suite on every change.** New `.github/workflows/ci.yml` (push to
   `main`, pull requests, `workflow_call`), matrix `ef: [pinned, latest]`. Each leg starts a
   throwaway SQL Server 2022 container with a per-run, masked `sa` password (no repository secret),
   points `SIMFORM_AUDITING_TEST_SQLSERVER` at it, runs restore, build, a vulnerable-package check
   and the tests, and fails if any test was skipped. Actions are pinned to commit SHAs.
   `publish.yml` now has a `ci` job calling it, the publish job `needs: ci`, and its own test step
   was removed. `SIMFORM_AUDITING_TEST_SQLSERVER` accepts either a server instance (Windows
   authentication) or a full connection string without a database name.
5. **AUD-006 — EF Core dependency bounded.** `Microsoft.EntityFrameworkCore` is
   `[$(EfCoreVersion), 11.0.0)` in `Directory.Packages.props` (nuspec: `[10.0.12, 11.0.0)`), because
   `DbContextAuditSink` uses an EF internal API (`EF1001`). `EfCoreVersion` is overridable
   (`-p:EfCoreVersion=...`), which is how CI tests the newest 10.0.x.
6. **AUD-007 — Audited bulk update re-reads in chunks.** New values are re-read in key chunks (500
   single-column / 50 composite) instead of one reload per row; rows the caller already tracked are
   reloaded in place so its instances stay current. A 200-row update went from 201 `SELECT`s to 2.
7. **AUD-008 — Retrying execution strategies supported.** `SaveChangesAuditedAsync()` /
   `SaveChangesAudited()` (namespace `Microsoft.EntityFrameworkCore`) run the save inside the
   strategy with a transaction — `SaveChanges(acceptAllChangesOnSuccess: false)`, then
   `AcceptAllChanges()` after commit — so a retry re-saves and re-audits exactly once. A plain
   `SaveChanges` on a retrying context still throws `AuditingConfigurationException`, whose message
   now names the helper. `AuditedBulkOperations` is unchanged: it still needs a non-retrying strategy
   or a caller-opened transaction inside the strategy.
8. **AUD-009 — Owned-type changes no longer flag `originalValuesUnavailable` falsely.** The
   attached-entity heuristic considered only the owner's columns, so a change made only inside an
   owned reference looked like an attach-without-load. It now also inspects the owned entries.
9. **AUD-010 — Truncation never splits a surrogate pair.** `MaxValueLength` truncation steps back
   one character rather than leave a lone high surrogate, which would be stored as U+FFFD.
10. **AUD-011 — Synchronous fail-open path.** `IAuditFailureHandler` gained
    `void OnAuditFailed(records, failure)`, called by synchronous `SaveChanges`. Its default runs
    `OnAuditFailedAsync` on the thread pool and waits, so it cannot deadlock under a
    `SynchronizationContext`; override it for a truly synchronous handler.
11. **AUD-012 — Demo gated to Development.** The `X-Dev-User` provider is registered only in
    Development, the `/api/audits` endpoints return 404 outside it, and history is capped at 500
    rows.

**Still open — owner action needed:**

- **AUD-003 — Git history.** Earlier commits still contain material removed from the current tree;
  the history must be rewritten or replaced with a fresh one before the repository is made public
  ([`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md) §3).
- **AUD-013 — License.** `LICENSE` is still a placeholder pending legal sign-off
  ([`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md) §1).

Test suite after these fixes: **186 tests** — 173 on SQLite in-memory, 13 SQL Server integration.
186/186 passed against a real SQL Server, and again with EF Core 10.0.14; with no server reachable,
173 pass and 13 skip.

## 18. 3.1.0 — code and security review fixes

An evidence-based review (`review/Simform.Data.Auditing_Review_2026-11-18.html`) reproduced five
defects with probes against SQLite and SQL Server 2022 and raised findings `SDA-001` to `SDA-008`.
All are addressed below. **Version `3.1.0`**: new public API (`ForEntity`, `ForEntityType`,
`BulkOperationMaxRows`, `[AuditScopeIndependent]`) and no schema change. Every behaviour change
turns a previously silent wrong result into a correct write or an explicit error.

1. **SDA-001 / SDA-002 — Over-long values are fitted to their columns instead of failing the
   write.** A 300-character string key (legal in `nvarchar(450)`), a composite key of two
   130-character parts, a 300-character name claim or a correlation id above 128 characters used to
   overflow `EntityId`/`UserName`/`CorrelationId` and, fail-closed, roll the business write back on
   SQL Server. New `Internal/AuditColumnFitter` reads each bounded column's maximum length from the
   model (so `configure` overrides are honoured), and stores an over-long value as a readable prefix +
   `#~` + its SHA-256 — deterministic, indexable, within the column — keeping the full value in
   `MetadataJson` as `full{Column}`. An over-long `EntityKeyJson` becomes `NULL` with
   `fullEntityKeyJson`, since a hashed prefix is not valid JSON. Applied to interceptor and bulk
   records alike. `MaxCorrelationIdLength` deliberately keeps no upper bound: a raised limit can no
   longer break a write.
2. **SDA-003 — Bulk operations match on the values they read.** Each `DELETE`/`UPDATE` statement
   is restricted by key (an index seek) and then, per row, by the values just read: the entity's
   concurrency tokens if it has any, otherwise every audited, comparable scalar column, all
   parameterised. A concurrent change to any of them makes the affected count differ, so
   `AuditConcurrencyException` replaces the stale old values and the misattribution the probe
   showed (another session's change recorded under this caller's name). Owned and complex parts are
   covered through a concurrency token. The README claim this contradicted is now true.
3. **SDA-005 — Bulk operations run in bounded chunks.** Keys are read first; then up to 500 rows per
   chunk (fewer for wide rows) are loaded, written, re-read and audited, then released. All chunks
   share one transaction. The change tracker never holds more than one chunk plus its records
   (`BulkConcurrencyTests.The_change_tracker_holds_at_most_one_chunk...`); peak working set for a
   100,000-row SQLite delete fell from 757 MB to 332 MB, most of the rest being the in-memory
   database itself. Write statements cover 50 rows: the per-row value check grows with rows², and
   10/50/100/167/333 were measured. The price of exact old values is time: about 15.6 s against
   9.7 s for that delete (most of either is one audit `INSERT` per row). New
   `AuditOptions.BulkOperationMaxRows` (default `null`) refuses an oversized call before writing.
4. **SDA-004 — Shared-options contexts are verified.** `AddDbContextPool`,
   `AddPooledDbContextFactory`, a singleton `AddDbContextFactory` and root resolution build options
   once from the root provider; a scoped custom user provider then silently attributed every row to
   one scope (probe: `UserId = null` for three different users in Production) and Development threw
   an unexplained scope-validation error. `AddDataAuditing(sp)` now recognises the root provider
   (`Internal/AuditRootScope`), resolves the shared interceptor from one long-lived scope, and
   requires every provider, enricher, sink and failure handler it holds to carry the new
   `[AuditScopeIndependent]` attribute — all built-ins do — or throws `AuditingConfigurationException`
   naming them. A pooled context re-checks once on save, for containers where the root cannot be
   recognised. Pooling with the built-in providers now works in Development too. See
   [IDENTITY.md §8](IDENTITY.md#8-dbcontext-pooling-and-factories).
5. **SDA-006 — Hand-made audit records are refused.** `AuditImmutabilityInterceptor` now also
   rejects an `Added` `AuditEntry` unless the pipeline is writing it (an internal `AsyncLocal`
   sink-write scope around every sink call, so custom sinks that save through a context still work)
   or the caller is inside `AuditSuppressionScope` (import and migration tooling).
6. **SDA-007 — Exact lookups.** `AuditEntryQueryExtensions.ForEntity<T>(db, keyValues)`,
   `ForEntity(db, entity)` and `ForEntityType<T>(db)` compute the stored type name and canonical
   (fitted) id and filter by equality — an index seek — replacing the README's
   `EntityType.EndsWith(...)` pattern, which scanned and also matched `ContractEmployee`. README and
   demo updated.
7. **SDA-008 (partial) — CI SQL Server image pinned by digest.** EF Core 11 support remains a
   separate, deliberate major (the sink's `EF1001` dependency must be re-verified).

Tests: 227 (210 SQLite + 17 SQL Server), all passing against SQL Server 2022, up from 186. New:
`ColumnFittingTests`, `BulkConcurrencyTests`, `SharedOptionsTests`, `AuditTrailIntegrityTests`,
`SqlServerHardeningTests`. One existing assertion changed by design:
`Bulk_update_reads_new_values_in_chunks_not_row_by_row` now allows the keys `SELECT` plus two per
chunk.

## 19. Unreleased — PoC review fixes (2026-11-19)

Each change below was reproduced first and has a regression test. Version left at 3.1.0: bumping
it (3.2.0 suggested — new options, more masking by default) is a release decision.

- **Database grants did not hold for a `db_owner` runtime login (AUD-001).** `DENY UPDATE, DELETE`
  does not stop `TRUNCATE` (needs `ALTER`), and a `db_owner` member can create and impersonate a
  fresh `db_owner` user. `docs/sql/audit-immutability.sql` is now a parameterised sqlcmd script
  (`AppPrincipal`, `AuditTable`) that refuses a principal in `db_owner`/`db_ddladmin`/
  `db_securityadmin`/`db_accessadmin` or holding database-wide `ALTER ANY USER`, `CONTROL` and the
  like; denies `UPDATE, DELETE, ALTER, TAKE OWNERSHIP`; and verifies the result as the principal.
  `CONTROL` is deliberately not denied: `DENY CONTROL` also denies `INSERT`/`SELECT` (caught by the
  script's own verification step). `SqlServerImmutabilityScriptTests` runs the shipped file.
  Ledger behaviour was checked too: `UPDATE`, `DELETE` and `TRUNCATE` are refused even for `sa`.
- **Framework secrets in generic columns (AUD-002).** New `AuditOptions.SensitiveEntityProperties`
  (type-scoped rules, base types and generic definitions included), defaulting to
  `IdentityUserToken.Value` and `DataProtectionKey.Xml`. Name list extended with `Cvc`, `Passcode`,
  `Pin`, `Otp`, `SecurityStamp`, `AuthenticatorKey`, `RecoveryCode(s)`, `Credential(s)`.
- **Non-finite numbers failed the save, even fail-open (AUD-003).** Written as `"NaN"`,
  `"Infinity"`, `"-Infinity"`. Any exception while building records now follows the failure mode
  (fail-closed: `AuditWriteException`; fail-open: handler, business write kept).
- **`byte[]` truncation had no marker (AUD-004).** Now `…[truncated](N bytes)`.
- **Caller-chosen correlation ids (AUD-005).** `AspNetCoreAuditOptions.TrustInboundCorrelationHeader`
  (default `true`).
- **Unobservable suppression (AUD-006).** A suppressed save with changes logs Warning 1106; rows
  inserted under `AuditSuppressionScope` get `"importedUnderSuppression": true` in `MetadataJson`.
- Test project pins `System.Security.Cryptography.Xml` 10.0.13 (vulnerable 10.0.12 comes in with
  the test-only Data Protection package).

Tests: 262 (242 SQLite + 20 SQL Server), all passing against SQL Server 2022.

## 20. 4.0.0 — review fixes (2026-11-20)

Response to `review/Simform.Data.Auditing_Review_2026-11-20.html`. Every finding was reproduced
before it was fixed, and each has a regression test (most in `Integration/AuditCompletenessTests.cs`).
Versioned **4.0.0** in `nuget/Directory.Build.props` (not yet published), together with the §19 changes. Major, by the
same rule as 3.0.0: this version changes defaults
(`TrustInboundCorrelationHeader` is now `false`; another `SaveChanges` interceptor registered after
auditing is now refused; on SQL Server, ids are no longer version 7 GUIDs), which alter what existing
consumers see.

| ID | Finding | Fix | Regression test |
|---|---|---|---|
| DAU-001 | Primitive collections recorded as the CLR type name | `AuditJsonSerializer` writes any non-string `IEnumerable` as a JSON array, element by element (same truncation and non-finite handling), at most `MaxValueLength` elements plus a `…[truncated](N items)` marker, nesting capped at 8. The `ToString()` fallback now tolerates any exception from user code (marker instead of a failed save). | `Primitive_collections_are_recorded_as_arrays_with_their_old_and_new_elements`, `A_collection_longer_than_MaxValueLength_is_cut_and_says_how_long_it_was`, `A_value_whose_ToString_throws_is_marked_and_never_fails_the_save` |
| DAU-002 | A later `SavingChanges` interceptor that throws left the audit transaction open | The package registers its immutability guard *before* the audit interceptor. The audit interceptor checks on every save that no `ISaveChangesInterceptor` follows it and throws `AuditingConfigurationException` naming them otherwise. A stale transaction found by the backstop is now logged (Warning 1108) instead of silently rolled back. | `A_SaveChanges_interceptor_registered_after_auditing_is_refused_before_a_transaction_opens`, `An_earlier_interceptor_that_throws_leaves_no_transaction_and_later_work_is_kept`, `A_refused_edit_of_an_audit_record_leaves_no_transaction_open`, `Command_interceptors_may_still_be_added_after_auditing` |
| DAU-003 | Key-changing bulk update committed with no records | A row the refresh cannot find under its old key now rolls the whole operation back with `InvalidOperationException` (EF 10's `UpdateSettersBuilder` exposes no setter list, so this is detected after the write, inside the transaction). | `An_audited_bulk_update_that_changes_a_key_is_rolled_back` |
| DAU-004 | v7 GUID key 99% fragmented on SQL Server; docs claimed otherwise | New `AuditOptions.IdGeneration` (`Automatic` default): SQL Server-sequential ids (EF Core's `SequentialGuidValueGenerator` layout) on the SQL Server provider, monotonic RFC 9562 v7 ids (12-bit counter) elsewhere. Docs corrected. Re-measured with the review's probe (3,000 audited single-row saves, SQL Server 2022): clustered PK fragmentation 99.0% → **1.0%**, leaf pages 207 → 104, `ORDER BY Id` in insertion order for 0/3,000 → **3,000/3,000** rows. | `Version7_ids_increase_even_within_one_millisecond`, `SqlServer_sequential_ids_increase_in_SQL_Server_sort_order`, `The_id_scheme_follows_the_provider_unless_configured`, `Records_sort_by_Id_in_the_order_they_were_written`, SQL Server: `Audit_ids_sort_in_creation_order_so_inserts_append_to_the_clustered_key` |
| DAU-005 | A throwing failure handler failed a committed save | Every handler call is guarded; the exception is logged at Critical (event 1107) and swallowed; `CancellationToken.None` is passed. | `A_throwing_failure_handler_never_fails_a_committed_save` (sync and async) |
| DAU-006 | Database cascade deletes unaudited and undocumented | README "Known limitations → Database-side cascade deletes" with the `ClientCascade` + `Include` remedy. | `Rows_removed_by_a_database_cascade_are_not_audited_which_is_the_documented_limit`, `Client_cascade_with_loaded_dependents_audits_every_removed_row` |
| DAU-007 | A suppressed save still produced records | `SavingChanges` skips capture when an earlier interceptor already supplied the result; a later one is refused by the DAU-002 check. | `A_save_suppressed_by_an_earlier_interceptor_writes_no_audit_record` |
| DAU-008 | `AsNoTracking()` bulk source with a shadow FK → false concurrency error | `LoadAsync` loads with `AsTracking()`, keeping the caller's filters. | `An_audited_bulk_delete_over_an_AsNoTracking_query_with_a_shadow_key_succeeds` |
| DAU-009 | Flaky `SharedOptionsTests` (ordered by v7 id) | Fixed at the cause: ids are now monotonic within a process, so `OrderBy(Id)` is deterministic. | `SharedOptionsTests`, 200 consecutive runs green |
| DAU-010 | Inbound correlation header trusted by default | `AspNetCoreAuditOptions.TrustInboundCorrelationHeader` now defaults to `false`; ASP.NET Core still continues an inbound `traceparent`. Tests that exercise the header opt in explicitly. | `An_untrusted_inbound_correlation_header_is_not_adopted` |

Not changed, deliberately: the opt-in `Json.ValueSerializerOptions` path still lets a fault in a
caller-supplied converter follow the failure mode (it is the caller's code, and hiding it would hide
a bug); `ValueEdgeCaseTests` now uses such a converter to exercise record-building faults. NuGet
lock files were not enabled: CI deliberately also builds against the newest EF Core 10.0.x, which a
locked restore would refuse.

## 21. 4.0.0 — second review pass (2026-11-23)

Response to `review/Simform.Data.Auditing_Review_2026-11-23.html`. Still **4.0.0** (unpublished);
no default or schema changes beyond §20. Each finding was reproduced by the review's probes, fixed,
and re-run.

| ID | Finding | Fix | Regression test |
|---|---|---|---|
| AUD-006 | A bulk update that *permutes* keys (a swap) committed on SQL Server with records pairing one row's old values with another row's new ones — every old key still existed, so the post-write check passed | `AuditedBulkOperations.ExecuteUpdateAsync` runs the caller's setters once against a throwaway `UpdateSettersBuilder<T>` and reads them with `BuildSettersExpression()` (public, marked EF-internal: EF1001 suppressed locally). Any setter whose target is a primary-key property — `e.Id`, `(long)e.Id`, `EF.Property<T>(e, "Id")` — is refused before any SQL is sent. The post-write `missing` check stays as a backstop. | `An_audited_bulk_update_that_sets_a_key_in_any_form_is_refused_before_anything_runs` (asserts 0 commands sent), `An_audited_bulk_update_of_non_key_properties_is_still_allowed`, SQL Server: `An_audited_bulk_update_that_swaps_keys_is_refused_and_changes_nothing` |
| AUD-007 | SQL Server-sequential ids were ordered by *process start*, not creation, across instances | The counter is now a `ClockSequence`: each value is `max(UtcNow.Ticks, previous + 1)` (lock-free CAS), so ids from several instances interleave in time order and stay strictly increasing within one. Probe P8 (two overlapping processes, sorted by SQL Server): creation order, previously not. | `SqlServer_sequential_ids_from_separate_processes_sort_in_the_order_they_were_created`, `The_clock_sequence_is_strictly_increasing_even_when_the_clock_stalls_or_steps_back` |
| AUD-008 | `MaxValueLength` limited a collection's element count and each element separately, so a value could reach ~`MaxValueLength`² characters (625 at 16) | `WriteCollection` builds the array in a buffer and keeps whole elements, in order, while the array's JSON text stays within `MaxValueLength`; then the `…[truncated](N items)` marker. The buffer is copied out only when complete. Probe P9: the whole record 625 → 49 characters. | `A_collection_value_stays_within_MaxValueLength_however_many_and_however_long_its_elements_are`, `A_collection_that_fits_is_recorded_whole_without_a_marker`, `A_collection_longer_than_MaxValueLength_is_cut_and_says_how_long_it_was` (updated to the new bound) |

Tests: 291 (269 SQLite + 22 SQL Server), all passing against SQL Server 2022.
