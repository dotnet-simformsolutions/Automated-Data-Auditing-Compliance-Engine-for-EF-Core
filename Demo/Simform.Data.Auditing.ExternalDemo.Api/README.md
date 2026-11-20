# Simform.Data.Auditing — external consumer demo

A standalone Department/Employee HR API that consumes `Simform.Data.Auditing` and
`Simform.Data.Auditing.AspNetCore` the way a real downstream Simform team would: as ordinary NuGet
packages, in a project this repository's own build does not touch.

## What "external" means here, specifically

This is not a folder inside the audited package's own solution — it is a **separate solution**
(`Simform.Data.Auditing.ExternalDemo.sln`), with:

- **`PackageReference`, not `ProjectReference`.** [`Simform.Data.Auditing.ExternalDemo.Api.csproj`](Simform.Data.Auditing.ExternalDemo.Api.csproj)
  references `Simform.Data.Auditing` and `Simform.Data.Auditing.AspNetCore` by version, exactly as
  it would reference any other NuGet package.
- **Its own [`nuget.config`](../nuget.config)**, pointing at nuget.org plus a local folder feed
  (`../artifacts`) holding the `.nupkg` files produced by `dotnet pack` at the repository root.
  `<clear />` stops it from inheriting sources from any config further up the directory tree.
- **Its own [`Directory.Build.props`](../Directory.Build.props) and
  [`Directory.Packages.props`](../Directory.Packages.props)**, so this project is not held to the
  audited package's own internal build standards (`TreatWarningsAsErrors`, central package
  management) and cannot accidentally inherit them.

Building this project only ever touches the **packed** `.dll`s inside the `.nupkg` files — never the
source in `../../src`. If the package's public surface were broken, or a dependency were missing from
its `.nuspec`, this project would fail to restore or build even though the main solution's own tests
pass. That is a real check the main solution's `ProjectReference`-based test suite cannot perform on
its own.

## Domain model

| | |
|---|---|
| **Department** | `Id`, `Name` |
| **Employee** | `Id`, `EmployeeNumber`, `FirstName`, `LastName`, `Email`, `Salary`, `DepartmentId`, `CreatedAt`, `UpdatedAt` |

`CreatedAt`/`UpdatedAt` are stamped by `HrDbContext.SaveChangesAsync` — ordinary business
bookkeeping, unrelated to auditing. The audit trail already records *when* a row changed, in
`AuditEntry.TimestampUtc`; these two columns exist because the business entity itself wants to know,
which is a separate concern from the audit trail.

## No auditing code in any controller

Search [`Controllers/`](Controllers/) for the word "audit" and the only hits are in XML doc comments
explaining what happens *elsewhere*. `DepartmentsController` and `EmployeesController` call
`db.SaveChangesAsync()` and nothing more — no audit record is constructed, no `AuditEntry` is added,
no correlation id is threaded through by hand. The one line in the entire project that even mentions
the audit table is in [`HrDbContext.OnModelCreating`](Data/HrDbContext.cs), and it is a mapping call,
not audit logic:

```csharp
modelBuilder.ApplyAuditingConfiguration(configure: audit => audit.ToTable("AuditEntries", "dbo"));
```

`AuditsController` is the one exception, and even it only *reads* the table — see below.

## Configured entirely through dependency injection

[`Program.cs`](Program.cs):

```csharp
builder.Services.AddDataAuditingForAspNetCore(
    configureAuditing: o => o.SourceName = "Simform.Data.Auditing.ExternalDemo.Api",
    configureAspNetCore: o =>
    {
        o.CorrelationHeader = "X-Correlation-ID";
        // Client-chosen correlation ids are ignored by default; the walkthrough below relies on
        // them, so they are trusted in Development only.
        o.TrustInboundCorrelationHeader = builder.Environment.IsDevelopment();
    });

// Development/test current-user provider — see Providers/DevelopmentCurrentUserProvider.cs
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserProvider, DevelopmentCurrentUserProvider>();

builder.Services.AddDbContext<HrDbContext>((sp, options) => options
    .UseSqlServer(builder.Configuration.GetConnectionString("Hr"))
    .AddDataAuditing(sp));
```

## Simulating different users

[`DevelopmentCurrentUserProvider`](Providers/DevelopmentCurrentUserProvider.cs) reads the acting user
from a request header. It is development/test tooling, so `Program.cs` registers it only when
`ASPNETCORE_ENVIRONMENT=Development`; in any other environment the header is ignored. The
`/api/audits` endpoints are likewise Development-only (they return 404 elsewhere), because the trail
holds personal data and this demo has no authentication. Send:

```
X-Dev-User: alice@example.com
X-Dev-Tenant: tenant-a     # optional
```

Omit the header entirely to simulate an unauthenticated request — the resulting audit records get
`UserId = null`, exactly as a real, unauthenticated `HttpContextCurrentUserProvider` request would
(see the package's `docs/IDENTITY.md` for why that is correct rather than a placeholder "anonymous").

## Running it

```bash
# From Demo/, once (or after changing the package source):
dotnet tool restore
dotnet restore

dotnet dotnet-ef database update --project Simform.Data.Auditing.ExternalDemo.Api
dotnet run --project Simform.Data.Auditing.ExternalDemo.Api
```

Opens Swagger UI at `http://localhost:5220/swagger` (the launch profile's default). The connection
string in `appsettings.json` targets SQL Server LocalDB, `(localdb)\MSSQLLocalDB`, database
`SimformAuditingExternalDemo`. To use another instance, override it without editing the file, for
example `ConnectionStrings__Hr="Server=.\SQLEXPRESS;Database=SimformAuditingExternalDemo;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True"`.

If the package changes, repack it at the repository root (`dotnet pack -c Release -o artifacts`)
before restoring here — see the note on NuGet caching below.

## The seven-point walkthrough

```bash
H='-H Content-Type:application/json -H X-Dev-User:alice@example.com -H X-Correlation-ID:walkthrough-1'

# Setup
DEPT=$(curl -s -X POST $H http://localhost:5220/api/departments -d '{"name":"Engineering"}')
DEPT_ID=$(echo $DEPT | jq -r .id)

# 1 & 2 — Create Employee; an Added AuditEntry is generated automatically
EMP=$(curl -s -X POST $H http://localhost:5220/api/employees \
  -d "{\"employeeNumber\":\"E-100\",\"firstName\":\"Priya\",\"lastName\":\"Shah\",\"email\":\"priya@acme.test\",\"salary\":85000,\"departmentId\":$DEPT_ID}")
EMP_ID=$(echo $EMP | jq -r .id)

# 3 & 4 — Update Employee; the Modified AuditEntry carries both OldValues and NewValues
curl -s -X PUT $H "http://localhost:5220/api/employees/$EMP_ID" \
  -d "{\"firstName\":\"Priya\",\"lastName\":\"Shah\",\"email\":\"priya@acme.test\",\"salary\":95000,\"departmentId\":$DEPT_ID}"

# 5 & 6 — Delete Employee; the Deleted AuditEntry carries OldValues, NewValues is null
curl -s -X DELETE $H "http://localhost:5220/api/employees/$EMP_ID"

# See all six records at once, sharing one correlation id
curl -s "http://localhost:5220/api/audits?correlationId=walkthrough-1&take=20"

# 7 — Multiple changes in one request share a CorrelationId: three employees, one SaveChangesAsync
curl -s -X POST -H Content-Type:application/json -H X-Dev-User:bob@example.com -H X-Correlation-ID:walkthrough-batch \
  http://localhost:5220/api/employees/batch \
  -d "{\"employees\":[{\"employeeNumber\":\"E-200\",\"firstName\":\"A\",\"lastName\":\"One\",\"email\":\"a1@acme.test\",\"salary\":50000,\"departmentId\":$DEPT_ID},{\"employeeNumber\":\"E-201\",\"firstName\":\"B\",\"lastName\":\"Two\",\"email\":\"b2@acme.test\",\"salary\":51000,\"departmentId\":$DEPT_ID}]}"

curl -s "http://localhost:5220/api/audits?correlationId=walkthrough-batch"
# -> 2 Added AuditEntry rows, both with correlationId = "walkthrough-batch"
```

Verified against SQL Server exactly this way while building the demo: 5 Added, 1 Modified, 1 Deleted
from the six-point walkthrough, plus 3 more Added rows from a batch call sharing one correlation id,
and two different `X-Dev-User` values correctly attributed to two different request groups.

## Audit endpoints

| Route | Purpose |
|---|---|
| `GET /api/audits?correlationId=&take=` | Recent audit entries, optionally filtered to one logical request |
| `GET /api/audits/{entityType}/{entityId}` | Full history of one entity — e.g. `GET /api/audits/Employee/1` |

## A note on NuGet caching while iterating

NuGet caches a resolved package by id **and version**, in `~/.nuget/packages`, regardless of which
source it came from. If you change the package's source and repack it *without* bumping the version,
`dotnet restore` here may still serve the stale cached copy. Either bump
`VersionPrefix`/`VersionSuffix` in the main repository's `src/Directory.Build.props` before
repacking, or clear the cache for just these two packages before restoring:

```bash
rm -rf ~/.nuget/packages/simform.data.auditing ~/.nuget/packages/simform.data.auditing.aspnetcore
dotnet restore
```
