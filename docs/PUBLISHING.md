# Publishing to NuGet.org

The pre-publish verification for `Simform.Data.Auditing`, how NuGet Trusted Publishing was set up,
and the real outcome. `0.1.0` was the first published version, `1.0.0` the second — see "Published"
near the end of this document for that history, and
[`IMPLEMENTATION-NOTES.md` §10](IMPLEMENTATION-NOTES.md) for the two real failures along the way
and how each was fixed. `2.0.0` — the two packages merged into one, see §12 there — is prepared and
verified, and now published alongside them — see "Published" for all three.

`3.0.0` (correctness fixes and a safe-by-default masking change, see
[`IMPLEMENTATION-NOTES.md` §16](IMPLEMENTATION-NOTES.md)) is the current version in the repository.
Every earlier version was published from a personal nuget.org account; future releases publish from
a Simform organization account — see "Publishing from the Simform organization" below, and
[`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md) for the full go-public checklist.

---

## Pre-publish checklist — results

Run against a clean tree, in this order, on the artifacts that will actually be published.

| # | Check | Result |
|---|---|---|
| 1 | Solution builds in Release mode | `Build succeeded. 0 Warning(s), 0 Error(s)` |
| 2 | Unit tests | 109/109 passing (SQLite tier — `--filter "FullyQualifiedName!~SqlServer"`) |
| 3 | Integration tests | 13/13 passing, against real SQL Server (`--filter "FullyQualifiedName~SqlServer"`) |
| 4 | `dotnet pack -c Release` | Produces both `.nupkg`/`.snupkg` pairs, version `0.1.0` |
| 5 | Inspect the `.nupkg` | 8 files each: nuspec, README, LICENSE, `lib/net10.0/{dll,xml}`, manifest/relationship files. No test assemblies, no demo files, no `obj`/`bin` cruft. |
| 6 | Package dependencies | Core: exactly the 5 packages the `.csproj` declares, all pinned to `10.0.12`. AspNetCore: exactly 1 dependency (`Simform.Data.Auditing` `0.1.0`) + a `FrameworkReference` to `Microsoft.AspNetCore.App` — no extra packages. |
| 7 | README and metadata | `id`, `version`, `authors`, `license`, `readme`, `projectUrl`, `description`, `copyright`, `tags`, `repository` all present. See "What this pass fixed" below. |
| 8 | Version number | `0.1.0` on both packages; the AspNetCore package's dependency on the core package also correctly reads `0.1.0` — not a stale cross-reference. |
| 9 | No secrets / connection strings / API keys / dev files / local config | Grepped both `.dll`s, both `.xml` doc files and both `.pdb`s for the real SQL Server hostname, `Trusted_Connection`, password-shaped strings, this machine's username, and the developer's email. Clean. See "What this pass fixed" below — it was not clean on the first attempt. |
| 10 | Package does not contain the Demo API | Confirmed no file matching `*Demo*`/`*ExternalDemo*` anywhere in either package; `samples/` and `external-demo/` are both `IsPackable=false` and `dotnet pack` never attempts to package them (its own output says so: *"This project cannot be packaged because packaging has been disabled"*). |

### What this pass fixed

Two real, concrete findings — not just re-confirmations of prior work.

**Local absolute file paths were embedded in the shipped binaries.** `Simform.Data.Auditing.dll`'s
debug directory, and `Simform.Data.Auditing.pdb` itself, both contained the literal path
`<repo-root>\src\Simform.Data.Auditing\...` from this development machine. That is local
configuration leaking into a public artifact — not a secret, but real, unnecessary, machine-specific
information about where the code happened to be built, and precisely what deterministic builds exist
to strip. The fix was already wired but not being triggered: `src/Directory.Build.props` sets
`ContinuousIntegrationBuild` to `true` only when the `CI` environment variable is `true`. **A publish
build must set it.** Confirmed directly: a plain `dotnet pack -c Release` embeds the local path;
`CI=true dotnet pack -c Release` does not. Every command below that produces publishable artifacts
includes `CI=true`.

**The package READMEs were stale and linked outside the package.** Both dated from before the
`AuditRecord` → `AuditEntry` rename (an early design iteration recorded in
[`IMPLEMENTATION-NOTES.md`](IMPLEMENTATION-NOTES.md)) and pointed readers at `docs/ARCHITECTURE.md`
— a path that exists in this repository, not inside the `.nupkg`, so it would 404 for anyone reading
the README on the nuget.org package page. Rewritten to be self-contained: a working quick-start
snippet, current type names, and a link to the repository rather than a relative path that only
resolves inside this checkout.

### Re-verified for `1.0.0`

Same ten checks, re-run in full against the version-bumped tree (`VersionPrefix` `0.1.0` → `1.0.0`
in `src/Directory.Build.props`, `external-demo/`'s `PackageReference`s updated to match) — not
assumed to still hold just because `0.1.0` passed.

| # | Check | Result |
|---|---|---|
| 1–3 | Build, unit tests, integration tests | Identical to before: `0 Warning(s), 0 Error(s)`; 109/109 SQLite; 13/13 SQL Server |
| 4 | `dotnet pack -c Release` | `Simform.Data.Auditing.1.0.0.nupkg`/`.snupkg`, `Simform.Data.Auditing.AspNetCore.1.0.0.nupkg`/`.snupkg` |
| 5, 10 | Contents, no Demo API | Identical file set to `0.1.0` — nuspec, README, LICENSE, `lib/net10.0/{dll,xml}`, manifest files only |
| 6, 8 | Dependencies, version | Core's 5 dependencies unchanged; AspNetCore's dependency on the core package correctly reads `1.0.0`, not a stale `0.1.0` |
| 7 | README/metadata | Unchanged content; `RepositoryUrl` now points at the real repo (see below) |
| 9 | No secrets/local paths | Clean — with one deliberate false-positive worth naming: the DLLs legitimately contained the then-current repository URL (under the original maintainer's personal GitHub account) in the `RepositoryUrl` assembly attribute, which matches a developer-name grep pattern but was the intended, accurate repository metadata at the time, not a leak. Checked the actual matched text before concluding that, rather than trusting the grep alone. |

Also re-ran the full `external-demo/` Create/Update/Delete walkthrough against the freshly packed
`1.0.0` build via the local feed — see the updated results table in
[`PACKAGING.md` §4](PACKAGING.md).

### Re-verified for `2.0.0` — the two-package merge

Same ten checks again, this time against a real structural change, not just a version bump:
`Simform.Data.Auditing.AspNetCore` merged into `Simform.Data.Auditing` (see
[`IMPLEMENTATION-NOTES.md` §12](IMPLEMENTATION-NOTES.md)).

| # | Check | Result |
|---|---|---|
| 1–3 | Build, unit tests, integration tests | `0 Warning(s), 0 Error(s)`; 109/109 SQLite; 13/13 SQL Server — unchanged, confirming the merge broke nothing at the test level |
| 4 | `dotnet pack -c Release` | One package now: `Simform.Data.Auditing.2.0.0.nupkg`/`.snupkg` |
| 5, 10 | Contents, no Demo API | 8 files — nuspec, README, LICENSE, `lib/net10.0/{dll,xml}`, manifest files. No `*Demo*`/`*AspNetCore*` project files anywhere |
| 6, 8 | Dependencies, version | **Down to one** `PackageReference` (`Microsoft.EntityFrameworkCore`) plus one `FrameworkReference` (`Microsoft.AspNetCore.App`) — the four `Microsoft.Extensions.*` packages `1.0.0` carried are gone, correctly pruned (see `PACKAGING.md` §1). Version reads `2.0.0` throughout |
| 7 | README/metadata | Core package README now documents the ASP.NET Core integration directly, with a real working quick-start; no reference to a second package left anywhere |
| 9 | No secrets/local paths | Clean — same scan as `1.0.0`, re-run rather than assumed still valid |

The structural proof that matters more than the checklist here: re-ran the full `external-demo/`
Create/Update/Delete walkthrough against the merged `2.0.0` build via the local feed, with **zero
source changes** in `external-demo/` beyond the single `.csproj` line —
`HttpContextCurrentUserProvider`, `CorrelationIdMiddleware`, and correlation grouping all still
resolve correctly now that they live in the one package instead of two. See
[`PACKAGING.md` §4](PACKAGING.md) for the results.

`2.0.0` is built, tested, packed, verified, and published — see "Published" below.

---

## 11. The NuGet.org publishing workflow

1. **Own the package ID.** The first `dotnet nuget push` of a given package ID on nuget.org claims
   it — for an organization this normally goes through a nuget.org **organization** account (not a
   personal one), so ownership belongs to Simform rather than one engineer.
2. **Verify the ID is available** (or already owned by Simform) at
   `https://www.nuget.org/packages/Simform.Data.Auditing` before the first push — a claimed ID
   cannot be reused by someone else, and there is no way to "return" one to try again under a
   different name later.
3. **Push** (§13) — the package appears on nuget.org within minutes, typically after an automated
   malware/vulnerability scan.
4. **Listing vs. indexing.** A newly pushed package is *indexed* immediately but can take a short
   while to appear in search; direct install by exact ID/version works right away.
5. **Nothing is truly deletable.** NuGet.org supports **unlisting** a version (hides it from search
   and the package page; anyone who already depends on that exact version keeps working) but not
   deleting it outright, except in narrow cases (accidental push within a short window, or
   Microsoft-mediated takedown for legal/security reasons). Publishing is a one-way door — this is
   the practical reason the checklist above exists.
6. **Every subsequent release** is the same three commands (build → test → pack) plus a version bump
   and another push — never an edit to an already-published version, which NuGet does not allow.

---

## 12. Creating and using a NuGet API key, securely

1. Sign in at nuget.org with the account (ideally the Simform **organization** account, not a
   personal one) that owns the `Simform.Data.Auditing` package ID.
2. **API Keys** → **Create**. Configure it narrowly, not broadly:
   - **Scope**: *Push new package and package versions* is enough for releases; avoid the broader
     *Push* + *Unlist* combination unless someone genuinely needs to unlist packages with this same
     key.
   - **Glob pattern**: `Simform.Data.Auditing*` — scopes the key to this package (and, historically,
     its now-merged `.AspNetCore` sibling — see `IMPLEMENTATION-NOTES.md` §12), so a leaked key
     cannot push to, or overwrite, an unrelated package on the same account.
   - **Expiration**: nuget.org caps keys at 365 days. Pick the shortest expiry that is not
     operationally painful, and put a reminder in wherever the team tracks recurring maintenance —
     an expired key fails loudly at push time, which is a far better failure mode than a
     never-expiring one sitting in a CI secret store indefinitely.
3. **Copy the key once** — nuget.org shows it exactly once, at creation. Store it in a secrets
   manager (CI provider secret store, Azure Key Vault, 1Password/Bitwarden for a small team) —
   **never** in a `.env` file, an `appsettings.json`, source control, or this chat. If it is ever
   pasted somewhere it should not have been, revoke it immediately from the same **API Keys** page
   and issue a new one; a leaked scoped key can only push to the one package it was scoped to, which
   is the entire reason to scope it narrowly in the first place.
4. **Use it as an environment variable at push time**, never hard-coded in a command you might paste
   into a shared terminal history or a script that gets committed:

   ```bash
   export NUGET_API_KEY="<the key, from your secrets manager>"
   dotnet nuget push "artifacts/*.nupkg" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json
   ```

   In CI (GitHub Actions, Azure DevOps, etc.), the same principle: reference the platform's secret
   store (`${{ secrets.NUGET_API_KEY }}` on GitHub Actions, a pipeline variable group marked secret
   on Azure DevOps) — the key text itself should never appear in a workflow YAML file or a log line.
5. **One key per publishing identity**, not one key shared across every team member's machine. If a
   laptop is lost or someone leaves the team, revoke *that* key without disrupting anyone else's.

---

## 13. `dotnet nuget push`

```bash
dotnet nuget push <PACKAGE_PATH> --api-key <API_KEY> --source <SOURCE> [options]
```

| Argument | Meaning |
|---|---|
| `<PACKAGE_PATH>` | Path to a `.nupkg`. Accepts a glob (`artifacts/*.nupkg`) to push several packages in one command — each still gets pushed as a separate NuGet operation. |
| `--api-key` | The key from §12. Can also come from a previously-saved source (`dotnet nuget add source ... --username ... --password ...` style storage), but passing it explicitly at push time, from an environment variable, is the clearer and more auditable habit. |
| `--source` | `https://api.nuget.org/v3/index.json` for the real nuget.org. **This is the one flag that most distinguishes "publishing for real" from every local-feed command used throughout this repository** — get it right. |

Useful additional flags:

- `--skip-duplicate` — do not fail the whole command if one of several packages in a glob push has
  already been pushed (idempotent re-runs of a CI publish step).
- `--no-symbols` — push only the `.nupkg`, skip the matching `.snupkg`. Not needed here; both should
  go up together so debugging works for anyone who installs the package.
- `-n` / `--no-service-endpoint` — bypasses NuGet.org's package-validation service endpoint; not
  something to use for a real publish, listed only because it shows up in some older documentation.

**Symbol packages push automatically.** `dotnet nuget push` detects a matching `.snupkg` next to the
`.nupkg` and pushes it to nuget.org's symbol server in the same operation — no separate command is
needed for `Simform.Data.Auditing.3.0.0.snupkg`.

---

## 14. How `Demo/` changes: local feed → published package

Nothing about *how the package is consumed* changes — that is the entire point of proving the
workflow against a real, external `PackageReference` consumer first (see
[`PACKAGING.md`](PACKAGING.md) §4). Only *where it resolves from* changes.

**Before (local feed, current state):**

```xml
<!-- Demo/nuget.config -->
<packageSources>
  <clear />
  <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  <add key="simform-local" value="../artifacts" />
</packageSources>
```

```xml
<!-- Simform.Data.Auditing.ExternalDemo.Api.csproj -->
<PackageReference Include="Simform.Data.Auditing" Version="3.0.0" />
```

**After publishing**, exactly one change, a removal rather than an addition:

1. **Delete the `simform-local` source** from `nuget.config` (or delete the file entirely — the
   inherited/default nuget.org source is then enough on its own):

   ```xml
   <packageSources>
     <clear />
     <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
   </packageSources>
   ```

2. **Nothing changes in the `.csproj`.** The `PackageReference` line is already exactly what it
   would be against the published package — same id, same version syntax. `dotnet restore` simply
   resolves `Simform.Data.Auditing 3.0.0` from nuget.org instead of the local folder feed.

```bash
cd Demo
rm -rf ~/.nuget/packages/simform.data.auditing
dotnet restore
```

Clearing the cache first matters here specifically because the local-feed version and the
to-be-published version are the *same* (`3.0.0`) — without clearing it, `dotnet restore` would happily
keep serving the cached copy from local packing rather than actually reaching nuget.org, and the
demo would appear to work without ever proving the real download path. (A version bump before
publishing would sidestep this entirely — restore would need to fetch the new version regardless of
what is cached.)

Everything from `dotnet dotnet-ef database update` onward — running the demo, the Create/Update/
Delete walkthrough, reading `AuditEntry` rows back through `GET /api/audits` — is identical to what
is already documented and verified in [`PACKAGING.md`](PACKAGING.md) §4, because the demo genuinely
never depended on *where* the package came from, only on it being an ordinary `PackageReference`.

---

## Published

**`Simform.Data.Auditing` 0.1.0 and `Simform.Data.Auditing.AspNetCore` 0.1.0 are live on
nuget.org**, pushed via [`.github/workflows/publish.yml`](../.github/workflows/publish.yml) using
NuGet Trusted Publishing (OIDC) rather than the manual command originally shown here — no API key
was ever created or handled for this. See
[`IMPLEMENTATION-NOTES.md` §10](IMPLEMENTATION-NOTES.md) for the two real failures hit getting
there (an `Environment` mismatch, then a glob pattern too narrow to cover the `.AspNetCore`
package) and how each was fixed. Confirmed from the push step's own log:

```
Pushing Simform.Data.Auditing.0.1.0.nupkg ...            Your package was pushed.
Pushing Simform.Data.Auditing.0.1.0.snupkg ...            Your package was pushed.
Pushing Simform.Data.Auditing.AspNetCore.0.1.0.nupkg ...  Your package was pushed.
Pushing Simform.Data.Auditing.AspNetCore.0.1.0.snupkg ... Your package was pushed.
```

The push succeeded immediately, but nuget.org held both packages in **Unlisted** state — visible
only in the account dashboard, `404` everywhere public (CDN, package page, registration index) —
while its automated validation scan ran. That took roughly 20–25 minutes for this first-ever
publish of both IDs. Once validation cleared, both moved to **Published** in the dashboard and every
public endpoint started returning `200`, confirmed directly:

```
GET https://api.nuget.org/v3-flatcontainer/simform.data.auditing/0.1.0/simform.data.auditing.0.1.0.nupkg          -> 200
GET https://api.nuget.org/v3-flatcontainer/simform.data.auditing.aspnetcore/0.1.0/...aspnetcore.0.1.0.nupkg       -> 200
GET https://www.nuget.org/packages/Simform.Data.Auditing/0.1.0                                                     -> 200
GET https://www.nuget.org/packages/Simform.Data.Auditing.AspNetCore/0.1.0                                          -> 200
```

Both are installable right now with an ordinary `dotnet add package Simform.Data.Auditing` — no
local feed, no special configuration, from any machine with a normal nuget.org source.

### `2.0.0` — the merged package

Pushed the same way, via the same workflow, confirmed from the log:

```
Pushing Simform.Data.Auditing.2.0.0.nupkg ...   Your package was pushed.
Pushing Simform.Data.Auditing.2.0.0.snupkg ...  Your package was pushed.
```

One package this time, not two — the point of the merge. Went through the same Unlisted →
Published validation window as every prior release before becoming publicly resolvable.

All of the above — `Simform.Data.Auditing` `0.1.0`, `1.0.0`, `2.0.0` and
`Simform.Data.Auditing.AspNetCore` `0.1.0`, `1.0.0` — was pushed from a personal nuget.org account,
through a trusted-publishing policy tied to the original maintainer's personal GitHub repository.
Their package metadata permanently points at that original personal repository URL; nuget.org does
not allow published metadata to be edited, only a version to be unlisted or deprecated. **Package
ownership must be transferred to the Simform organization account on nuget.org** (add the
organization as an owner from the package's **Manage owners** page, accept, then remove the personal
account).

### Publishing from the Simform organization

[`.github/workflows/publish.yml`](../.github/workflows/publish.yml) no longer names any account. The
nuget.org account that owns the package is an organization account, supplied through the GitHub
repository variable **`NUGET_USER`** (Settings → Secrets and variables → Actions → Variables); the
publish job's first step fails fast if it is unset. That job `needs` a `ci` job, which runs
[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) — the full suite, SQL Server tier
included — so nothing is published unless it passes. The trusted-publishing policy on nuget.org must be
recreated under that organization account with:

| Field | Value |
|---|---|
| Repository Owner | `dotnet-simformsolutions` |
| Repository | `Automated-Data-Auditing-Compliance-Engine-for-EF-Core` |
| Workflow File | `publish.yml` |
| Environment | `staging` |
| Packages | `Simform.Data.Auditing` (or the glob `Simform.Data.Auditing*`) |

The old policy, tied to the personal repository, will not match tokens from the new one — the
token exchange fails rather than publishing under the wrong identity.

### The license, before anything else is published

[`LICENSE`](../LICENSE) is still an MIT **placeholder** pending Simform legal sign-off. That
decision is not a blank slate: `Simform.Data.Auditing` `0.1.0`, `1.0.0` and `2.0.0`, and
`Simform.Data.Auditing.AspNetCore` `0.1.0` and `1.0.0`, are already live on nuget.org with `MIT` as
their license expression, which means those versions have effectively been released under MIT —
anyone who downloaded them received that grant. nuget.org only allows unlisting, not deletion, so
**legal must be told this before the license decision is made**. See
[`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md).

### `Simform.Data.Auditing.AspNetCore` going forward

Merged into the core package at `2.0.0` (see `IMPLEMENTATION-NOTES.md` §12). No further versions
will be published from it. `0.1.0` and `1.0.0` stay resolvable — NuGet has no delete, only unlist —
so nothing already depending on those exact versions breaks. Unlisting it so it stops appearing in
search is a manual step on the nuget.org dashboard (**Manage Packages → Edit → Unlist**), not
something the automated publish workflow does.

### The equivalent manual command

For a future version, or a publish from somewhere other than this GitHub Actions workflow, this is
what the trusted-publishing workflow's `dotnet nuget push` step is equivalent to:

```bash
# Build the artifacts that will actually be published — CI=true matters, see the checklist above.
cd <repo-root>
CI=true dotnet build -c Release
dotnet test -c Release --no-build
CI=true dotnet pack -c Release -o artifacts

# Requires NUGET_API_KEY to already be set from a secrets manager — see §12. Never inline the key
# itself into this command.
dotnet nuget push "artifacts/*.nupkg" \
  --api-key "$NUGET_API_KEY" \
  --source https://api.nuget.org/v3/index.json \
  --skip-duplicate
```
