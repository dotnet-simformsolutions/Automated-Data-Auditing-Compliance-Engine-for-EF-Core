# Packaging and the local NuGet feed

How `Simform.Data.Auditing` is prepared for distribution, and the exact commands to build it, pack
it, publish it to a local feed, and install/update it in a consuming application — proven end to end
against a real, separate consumer (`Demo/`) with no project reference in sight.

Not published to nuget.org from this document. Everything here stays local. (Publishing itself is
covered in [`PUBLISHING.md`](PUBLISHING.md).)

> **One package, not two.** Through `1.0.0` this was `Simform.Data.Auditing` plus a companion
> `Simform.Data.Auditing.AspNetCore`. On review, the two were merged into a single
> `Simform.Data.Auditing` package at `2.0.0` — see
> [`IMPLEMENTATION-NOTES.md` §12](IMPLEMENTATION-NOTES.md) for the trade-off that decision made and
> why. Everything below describes the current, single-package state; where a number changed because
> of the merge, it's called out.

---

## 1. Package identity

| | |
|---|---|
| Package ID | `Simform.Data.Auditing` |
| Version | **`3.0.0`** — no prerelease suffix. Major, not minor: `SensitivePropertyNames` now masks common secret names by default, so values a `2.0.0` consumer captured in clear are masked after upgrading (see [`IMPLEMENTATION-NOTES.md` §16](IMPLEMENTATION-NOTES.md)). The previous major bump, `2.0.0`, was for the same kind of reason: merging in the ASP.NET Core integration added an unconditional `FrameworkReference`, a dependency-footprint change existing `1.0.0` consumers on a non-web host wouldn't expect within the same major version. |
| License | `MIT`, **placeholder** — see §2 |
| Target framework | `net10.0` |

Set in [`nuget/Directory.Build.props`](../nuget/Directory.Build.props).

---

## 2. Package metadata

| Requirement | Where | What it looks like |
|---|---|---|
| Package metadata | `nuget/Directory.Build.props` | `Authors`, `Company`, `Copyright`, `PackageTags`, `Description` |
| README included | `nuget/Directory.Build.props` packs the **repository-root** `README.md` | `<PackageReadmeFile>README.md</PackageReadmeFile>`, packed to the archive root |
| XML documentation | `nuget/Directory.Build.props` | `GenerateDocumentationFile=true`; `TreatWarningsAsErrors=true` with CS1591 never suppressed means a public member with no doc comment is a **build error**, not a lint suggestion |
| Repository/project metadata | `nuget/Directory.Build.props` | `RepositoryUrl`, `RepositoryType=git`, `PackageProjectUrl` |
| License information | `nuget/Directory.Build.props` + [`LICENSE`](../LICENSE) | `PackageLicenseExpression=MIT`, plus the file itself packed into the `.nupkg` |
| Symbols/source package | `nuget/Directory.Build.props` | `IncludeSymbols=true`, `SymbolPackageFormat=snupkg` |

### One README, not two

Through `2.0.0`, the packed README was a separate copy living at
`nuget/Simform.Data.Auditing/README.md`, distinct from the repository-root `README.md` — two files
that could (and once did) drift out of sync. That per-project copy is gone: `Directory.Build.props`
now packs the repository-root `README.md` directly (`Include="$(MSBuildThisFileDirectory)../README.md"`),
so the file GitHub renders on the repo homepage is byte-for-byte the file nuget.org renders on the
package page — confirmed with a `diff` between the working tree and the unzipped `.nupkg` contents
after every pack.

This only works because the root README's internal links are all absolute GitHub URLs
(`https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core/blob/main/...`) rather than repo-relative paths. A relative link resolves
fine when GitHub renders the file in place, but 404s from the nuget.org page, which serves only what
is packed, not the rest of the repository — this is exactly the bug found and fixed at `1.0.0` (see
[`IMPLEMENTATION-NOTES.md`](IMPLEMENTATION-NOTES.md)), recurring in a new form and closed the same
way: make the link absolute rather than relative.

### The two placeholders, stated plainly

- **License.** `MIT` is a placeholder so the package installs cleanly (a package with no license
  information at all is a NuGet warning in its own right) — it is **not** Simform's finalized
  choice. [`LICENSE`](../LICENSE) says so explicitly, in its first line, so nobody mistakes the
  placeholder for a decision. The real license needs sign-off from Simform's legal/engineering
  leadership before the repository is made public. Note that the decision is not entirely open:
  `Simform.Data.Auditing` `0.1.0`, `1.0.0` and `2.0.0`, and `Simform.Data.Auditing.AspNetCore`
  `0.1.0` and `1.0.0`, are already live on nuget.org with `MIT` in their package metadata, so those
  versions have effectively been released under MIT — see [`PUBLISHING.md`](PUBLISHING.md) and
  [`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md).
- **Repository URL.** `https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core`, under the Simform
  organization. The already-published versions still point at the original personal repository URL;
  published nuget.org metadata cannot be changed, only unlisted or deprecated.

### Only what is required

```bash
unzip -l artifacts/Simform.Data.Auditing.3.0.0.nupkg
```

```
  Name
  ----
  _rels/.rels
  Simform.Data.Auditing.nuspec
  LICENSE
  README.md
  lib/net10.0/Simform.Data.Auditing.dll
  lib/net10.0/Simform.Data.Auditing.xml
  [Content_Types].xml
  package/services/metadata/core-properties/....psmdcp
```

One `lib/net10.0` folder (the compiled DLL and its XML docs), the readme, the license, and the
manifest files NuGet itself requires. No images, no test assemblies, no `obj/`/`bin/` debug cruft, no
`.pdb` (that lives in the separate `.snupkg`).

The dependency list is minimal — and it got smaller at `2.0.0`, for a real reason:

```bash
unzip -p artifacts/Simform.Data.Auditing.3.0.0.nupkg Simform.Data.Auditing.nuspec | grep -E "dependency|frameworkReference"
```

```xml
<dependency id="Microsoft.EntityFrameworkCore" version="[10.0.12, 11.0.0)" exclude="Build,Analyzers" />
...
<frameworkReference name="Microsoft.AspNetCore.App" />
```

The EF Core dependency is bounded above. `DbContextAuditSink` reaches EF's update entries through
an internal API (`EF1001`) that may change in any major release, so `Directory.Packages.props`
declares `Version="[$(EfCoreVersion), 11.0.0)"` and the nuspec says `[10.0.12, 11.0.0)`: a consumer
on EF Core 11 gets a restore error rather than a runtime failure. `EfCoreVersion` defaults to
`10.0.12` and can be overridden (`dotnet build -p:EfCoreVersion=10.0.14`); CI uses that to run the
suite against the newest EF Core 10 patch as well. Raise the bound only after the suite passes on
the new major version.

One NuGet dependency, one framework reference. At `1.0.0` the core package listed five
`PackageReference`s (`Microsoft.EntityFrameworkCore` plus four `Microsoft.Extensions.*`
abstractions). Once the `FrameworkReference` to `Microsoft.AspNetCore.App` was added for the merge,
NuGet's package-pruning check (`NU1510`) flagged those same four `Microsoft.Extensions.*` packages
as redundant — the ASP.NET Core shared framework already supplies those exact assemblies. Removing
them was the check's own recommendation, not a manual optimization; see
[`IMPLEMENTATION-NOTES.md`](IMPLEMENTATION-NOTES.md) §12 for the full story, and §8 there for an
earlier, different dependency-list bug (an unrelated central-package-management setting) this
package has also already had fixed.

`FrameworkReference` never adds package weight for a consumer that already has the ASP.NET Core
shared framework installed — which is the case for the `2.0.0` trade-off's cost: a consumer that
does **not** have it (a console app, a Worker Service) now needs it anyway, just to install this
package at all. That is the whole trade-off §12 discusses.

---

## 3. The exact commands

Run from the repository root unless noted otherwise.

### Build

```bash
dotnet build -c Release
```

```
Build succeeded.
    0 Warning(s)
    0 Error(s)
```

### Test

```bash
dotnet test -c Release --no-build
```

```
Passed!  - Failed: 0, Passed: 186, Skipped: 0, Total: 186
```

186 tests: 173 on SQLite in-memory (the provider-independence enforcement mechanism — see
[`ARCHITECTURE.md`](ARCHITECTURE.md)) plus 13 integration tests re-run against real SQL Server,
which skip cleanly rather than fail if no server is reachable (173 passed, 13 skipped; see
[`IMPLEMENTATION-NOTES.md` §7](IMPLEMENTATION-NOTES.md)). `SIMFORM_AUDITING_TEST_SQLSERVER` selects
the server: an instance name for Windows authentication (default `(localdb)\MSSQLLocalDB`), or a
full connection string without a database name for SQL authentication.

In GitHub Actions, [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) runs this on every
push to `main` and every pull request against a throwaway SQL Server 2022 container (per-run
generated, masked `sa` password; no repository secret), for both the pinned and the newest EF Core
10.0.x, after a vulnerable-package check — and fails if any test was skipped.

### Pack

```bash
rm -rf artifacts        # PowerShell: Remove-Item artifacts -Recurse -Force -ErrorAction SilentlyContinue
CI=true dotnet pack -c Release -o artifacts
```

`CI=true` matters for anything that leaves this machine — it is what turns on
`ContinuousIntegrationBuild` (`nuget/Directory.Build.props`), which strips this machine's local
absolute file paths out of the compiled DLL and PDB. Confirmed directly while preparing this package
for a NuGet.org publish: without it, `C:\...\src\Simform.Data.Auditing\...` ends up embedded in the
shipped binary; with it, the path is gone. See
[`PUBLISHING.md`](PUBLISHING.md)'s pre-publish checklist for the full before/after. For local
iteration where nobody else will ever see the DLL, the plain `dotnet pack -c Release -o artifacts`
shown elsewhere in this document is fine — the distinction only matters for artifacts meant to leave
this machine.

Produces:

```
Simform.Data.Auditing.3.0.0.nupkg
Simform.Data.Auditing.3.0.0.snupkg
```

### Create a local NuGet feed

No server needed — NuGet treats a plain folder of `.nupkg` files as a valid package source.
`artifacts/` above already *is* one. To use it from elsewhere, either reference that path directly or
copy the package into a dedicated feed folder:

```bash
mkdir -p ~/.simform-local-feed        # or wherever suits you
cp artifacts/*.nupkg ~/.simform-local-feed/
```

This repository uses the first form: [`Demo/nuget.config`](../Demo/nuget.config)
points straight at `../artifacts`, so there is one fewer copy step to keep in sync while iterating.

### Add package source

```bash
dotnet nuget add source "<repo-root>/artifacts" --name simform-local
```

Or, as this repository does it, declare it in a project-local `nuget.config` (see
[`Demo/nuget.config`](../Demo/nuget.config)) so the source travels with the
project rather than depending on a machine-wide `dotnet nuget add source` step:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
    <add key="simform-local" value="../artifacts" />
  </packageSources>
</configuration>
```

Confirm it registered:

```bash
dotnet nuget list source
```

```
Registered Sources:
  1.  nuget.org [Enabled]
      https://api.nuget.org/v3/index.json
  2.  simform-local [Enabled]
      <repo-root>/artifacts
```

### Install the package

In the consuming project's `.csproj`:

```xml
<PackageReference Include="Simform.Data.Auditing" Version="3.0.0" />
```

That's the only reference needed now, for both the core interceptor and the ASP.NET Core
integration (`AddDataAuditingForAspNetCore`, `UseCorrelationId`, etc., all still under the
`Simform.Data.Auditing.AspNetCore` namespace — nothing in consumer code needed to change for the
merge, only the `.csproj`).

Or via the CLI, from the consuming project's directory:

```bash
dotnet add package Simform.Data.Auditing --version 3.0.0 --source simform-local
dotnet restore
```

### Update the package

Bump the version at the repository root (`nuget/Directory.Build.props`'s `VersionPrefix`, or add a
`VersionSuffix` for a prerelease), repack, then update the reference in the consumer:

```bash
# at the repository root
dotnet pack -c Release -o artifacts

# in the consuming project
dotnet add package Simform.Data.Auditing --version <new-version> --source simform-local
```

**If the version number does not change**, NuGet's global cache (`~/.nuget/packages`) can serve a
stale copy keyed by id+version regardless of which feed it came from. Clear that entry rather than
the whole cache:

```bash
rm -rf ~/.nuget/packages/simform.data.auditing
dotnet restore
```

### Inspect package contents

```bash
# File listing
unzip -l artifacts/Simform.Data.Auditing.3.0.0.nupkg

# The manifest — metadata, dependencies, framework references
unzip -p artifacts/Simform.Data.Auditing.3.0.0.nupkg Simform.Data.Auditing.nuspec

# The registered sources for a project
dotnet nuget list source

# What a specific project actually resolved (after restore)
dotnet list package                              # direct + transitive, with versions
dotnet list package --include-transitive
```

A `.nupkg`/`.snupkg` is an ordinary zip archive — any zip tool opens it, including Windows Explorer
after renaming the extension to `.zip`.

---

## 4. The end-to-end workflow, proven

Steps 1–3 above (build, test, pack) plus the local feed exist purely to support this: an application
that has **never seen the package's source code**, consuming it exactly the way a real downstream
Simform team would.

[`Demo/Simform.Data.Auditing.ExternalDemo.Api`](../Demo/Simform.Data.Auditing.ExternalDemo.Api)
is that application. It was built from scratch consuming the package through `PackageReference`
only — there has never been a project reference between it and `nuget/` to remove, which is the
clearest proof available that "external consumption" here is not aspirational.

```bash
# 4. Local feed already exists at artifacts/ (§3 "Create a local NuGet feed")

# 5–6. The demo's own nuget.config points at it, and its .csproj references the package by
#      PackageReference + explicit version — see Demo/nuget.config and
#      Demo/Simform.Data.Auditing.ExternalDemo.Api/*.csproj.
cd Demo
dotnet restore                     # resolves Simform.Data.Auditing 3.0.0 from the local feed

dotnet dotnet-ef database update --project Simform.Data.Auditing.ExternalDemo.Api

# 7. Run the demo API
dotnet run --project Simform.Data.Auditing.ExternalDemo.Api
```

```bash
# 8. Create / Update / Delete
H='-H Content-Type:application/json -H X-Dev-User:merge-verify@example.com -H X-Correlation-ID:pkg-merge-2.0.0'

DEPT=$(curl -s -X POST $H http://localhost:5220/api/departments -d '{"name":"Merge Verification"}')
DEPT_ID=$(echo $DEPT | jq -r .id)

EMP=$(curl -s -X POST $H http://localhost:5220/api/employees \
  -d "{\"employeeNumber\":\"MRG-1\",\"firstName\":\"Merge\",\"lastName\":\"Verify\",\"email\":\"merge@acme.test\",\"salary\":60000,\"departmentId\":$DEPT_ID}")
EMP_ID=$(echo $EMP | jq -r .id)

curl -s -X PUT $H "http://localhost:5220/api/employees/$EMP_ID" \
  -d "{\"firstName\":\"Merge\",\"lastName\":\"Verify\",\"email\":\"merge@acme.test\",\"salary\":65000,\"departmentId\":$DEPT_ID}"

curl -s -X DELETE $H "http://localhost:5220/api/employees/$EMP_ID"

# 9–10. Verify AuditEntry records, and OldValues/NewValues/UserId/CorrelationId within them
curl -s "http://localhost:5220/api/audits?correlationId=pkg-merge-2.0.0&take=10"
```

### What came back, running this exact sequence against the merged `2.0.0` build

| Action | Entity | UserId | CorrelationId |
|---|---|---|---|
| Added | Department | `merge-verify@example.com` | `pkg-merge-2.0.0` |
| Added | Employee | `merge-verify@example.com` | `pkg-merge-2.0.0` |
| Modified | Employee | `merge-verify@example.com` | `pkg-merge-2.0.0` |
| Deleted | Employee | `merge-verify@example.com` | `pkg-merge-2.0.0` |

Every record correctly shaped for its action, every record attributed to the simulated user via
`HttpContextCurrentUserProvider`, every record sharing one correlation id via
`CorrelationIdMiddleware` — both resolving from the single merged package, with zero source changes
in `Demo/` beyond the `.csproj` reference. This is the direct proof that the merge did not
silently break the ASP.NET Core integration it absorbed.

---

## 5. Production-scope additions the initial release does not include

Explicitly out of scope here, and already named as such in
[`ARCHITECTURE.md`](ARCHITECTURE.md)'s initial-vs-production scope table: package signing,
CI-verified SourceLink against the public repository, `PublicApiAnalyzers` for a frozen public surface, and an
actual legal decision on the license. None of them change how the package behaves; all of them
matter before a real publish.

## 6. Publishing to NuGet.org

A separate document — [`PUBLISHING.md`](PUBLISHING.md) — covers the full pre-publish checklist
(build, test, pack, inspect, dependencies, README/metadata, version, secrets/local-file scan, demo
exclusion — all ten, with results), the NuGet.org publishing workflow, secure API key creation and
use, the exact `dotnet nuget push` command, and how `Demo/` moves from the local feed to
the published package.
