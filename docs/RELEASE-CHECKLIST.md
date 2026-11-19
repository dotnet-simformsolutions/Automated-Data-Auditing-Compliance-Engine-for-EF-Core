# Release checklist: making the repository public and publishing 3.0.0

What must be true before this repository is made public, and before the next version goes to
nuget.org. Each item names who has to act. Items marked **blocker** stop the release on their own.

## 1. License — legal sign-off (blocker)

`LICENSE` is still a placeholder: MIT text under a "pending legal sign-off" banner, with a matching
comment on `PackageLicenseExpression` in `nuget/Directory.Build.props`.

- **Tell Simform legal now, before the decision is made:** these versions are already live on
  nuget.org with `MIT` in their package metadata:
  - `Simform.Data.Auditing` `0.1.0`, `1.0.0`, `2.0.0`
  - `Simform.Data.Auditing.AspNetCore` `0.1.0`, `1.0.0`

  nuget.org allows a version to be unlisted, never deleted, and anyone who has already downloaded one
  holds a copy under the license it shipped with. In practice those versions have been released
  under MIT, whatever is decided for later ones.
- Once legal/leadership approve a license: replace `LICENSE`, remove its banner, update
  `PackageLicenseExpression`, and remove the "pending legal sign-off" comment above it.

## 2. Repository ownership (blocker)

- The public repository is `https://github.com/dotnet-simformsolutions/Automated-Data-Auditing-Compliance-Engine-for-EF-Core`, in the Simform GitHub organization, with `main` as the
  default branch. Every absolute link in `README.md`, which is also the nuget.org package page, and
  `RepositoryUrl` in `nuget/Directory.Build.props` point there. Keep `main` as the default branch,
  or those links break.

## 3. Git history (blocker)

A new commit removes things from the current tree, not from history, and a public repository
publishes its whole history. The existing commits still contain:

- the two removed screenshots (`docs/images/*.png`), including real-looking personal email addresses
  and third parties' NuGet usernames;
- an internal machine name in connection strings;
- personal GitHub and nuget.org account names, and local `C:\` paths.

Publish from a fresh history (a single squashed initial commit pushed to the new public repository),
or rewrite the existing history with `git filter-repo` before the repository is made public.

## 4. nuget.org package ownership (blocker for publishing)

The packages are owned by an individual's nuget.org account today. Until that changes, the
company's package stays controlled by one person.

1. Use a nuget.org **organization** account owned by Simform, with at least two admins.
2. Add that organization as an owner of `Simform.Data.Auditing` and
   `Simform.Data.Auditing.AspNetCore`. Once it is confirmed, remove the personal account.
3. Under the organization account, create the Trusted Publishing policy: Repository Owner `dotnet-simformsolutions`,
   Repository `Automated-Data-Auditing-Compliance-Engine-for-EF-Core`, Workflow File `publish.yml`, Environment `staging`. Delete the
   old policy that names the personal repository. Without this step, publishing fails after the
   move.
4. In the GitHub repository, set the Actions variable `NUGET_USER` to the organization account's
   nuget.org name. `.github/workflows/publish.yml` fails before building if it is missing.

Already-published versions permanently point at the original personal repository URL in their
metadata. That cannot be edited. Consider deprecating `Simform.Data.Auditing.AspNetCore` on
nuget.org, with `Simform.Data.Auditing` as the alternative, since it was merged into the core
package at `2.0.0`.

## 5. Screenshots (optional)

Both screenshots were removed from `README.md` and are no longer packed into the `.nupkg`. The
masked-salary screenshot is replaced by a text example. To bring images back:

- regenerate them from data that uses `@example.com` addresses only;
- crop out anything showing other people's accounts (for example, NuGet usernames);
- add them back to the pack items in `nuget/Directory.Build.props`. Anything packed is public and
  permanent on nuget.org.

## 6. Public message (decision)

The documentation no longer describes the project as a "POC". Confirm with leadership that a
supported, public Simform package is the intended message. That includes how issues and pull
requests will be handled once the repository is public.

## 7. Repository protection (blocker)

Repository admin, before the repository is made public:

- [ ] In branch protection (or a ruleset) for `main`, make the CI checks
      **"Build and test (EF Core pinned)"** and **"Build and test (EF Core latest)"** from
      `.github/workflows/ci.yml` required, so nothing merges without the full suite — SQL Server tier
      included — passing.
- [ ] Enable GitHub **secret scanning** and **push protection** for the repository.

## 8. Database grants (required in production)

The EF layer refuses tracked edits and `ExecuteUpdate`/`ExecuteDelete` against audit rows, but it
cannot see raw SQL (`ExecuteSql`), other tools or other applications. Release notes and the adopting
team's deployment runbook must state that applying
[`sql/audit-immutability.sql`](sql/audit-immutability.sql) — `DENY UPDATE, DELETE, ALTER` on the audit
table for the application's principal — is a **required** production step, not an optional
hardening, and that the application's runtime login must not be `db_owner`: migrations run under a
separate login.

## 9. Publishing 3.0.0

`3.0.0` is a major version because common secret names are now masked by default — matched by word,
so `UserPassword` or `ResetToken` are masked too — which changes what existing consumers' audit rows
contain. Release notes should lead with that (and with `NonSensitivePropertyNames` for over-masked
names), then the fixes listed in `docs/IMPLEMENTATION-NOTES.md`, including the startup options
validation and `SaveChangesAuditedAsync` for retrying execution strategies.

Before running the workflow:

- [ ] CI is green on `main` for both EF Core matrix legs (`publish.yml` re-runs it and publishes only
      if it passes). Locally, `dotnet test` passes with the SQL Server tier running, not skipped
      (LocalDB, or `SIMFORM_AUDITING_TEST_SQLSERVER` set).
- [ ] `dotnet pack -c Release -o artifacts`, then restore and run `Demo/` against the packed `3.0.0`.
- [ ] Items 1–4 and 7 above are done, and the release notes carry item 8's required production step.
