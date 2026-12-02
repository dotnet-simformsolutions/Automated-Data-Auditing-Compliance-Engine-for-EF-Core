# Release checklist: making the repository public and publishing 4.0.0

What must be true before this repository is made public, and before the next version goes to
nuget.org. Each item names who has to act. Items marked **blocker** stop the release on their own.

## Status (2026-12-01)

| # | Item | Status |
|---|---|---|
| 1 | License sign-off | **Done** — MIT confirmed for 4.0.0; pending banner removed from `LICENSE` |
| 2 | Repository ownership | **Done** — `dotnet-simformsolutions`, default branch `main`, `RepositoryUrl` matches |
| 3 | Git history | **Prepared, not applied** — squashed single-commit branch `public-release` built locally; a repository admin decides how it replaces `main` (see §3) |
| 4 | nuget.org ownership, trusted-publishing policy, `NUGET_USER` | **Partly done** — trusted-publishing policy and `NUGET_USER` set under the personal account `dharvi-patel`; moving ownership to a Simform organization is still open |
| 6 | Public message | **Open** — leadership |
| 7 | Branch protection, secret scanning | **Open** — repository admin; branch protection needs the repository public (or a paid plan) |
| 8 | Database grants in release notes | **Done** — `docs/RELEASE-NOTES-4.0.0.md`, "Required production step" |
| 9 | Pre-run checks | CI green with 301/301 tests (SQL Server tier included) on `02468b2`; package packs and `Demo/` builds against the packed 4.0.0. **Open:** run `Demo/` against SQL Server |

For publishing to nuget.org alone (repository still private), items 1 and 4 are the blockers;
items 3, 6 and 7 gate making the repository public.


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

A squashed branch, `public-release`, has been prepared locally: one root commit with no parent, the
current tree minus `review/`. Its tree was scanned for non-example email addresses, local `C:\`
paths, non-local server names, images and personal account names; none were found. Once approved, a
repository admin can, for example, push it to a new public repository as `main`, or replace this
repository's `main` with it (a force push, which breaks every existing clone and fork). Any copy of
the old history — clones, forks, `public-main` — must be deleted, or it remains readable.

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

## 9. Publishing 4.0.0

4.0.0 is the first nuget.org release since 2.0.0 (3.0.0 and 3.1.0 were never published), so it
ships both majors' breaking changes. `docs/RELEASE-NOTES-4.0.0.md` leads with them: secret names
masked by default, interceptor ordering enforced, the correlation header and `traceparent` no longer
trusted by default, SQL Server-sequential audit ids, and fail-closed rolling back a caller-owned
transaction.

Before running the workflow:

- [x] CI is green on `main` for both EF Core matrix legs (`publish.yml` re-runs it and publishes only
      if it passes), with the SQL Server tier running, not skipped — 301/301 on `02468b2`.
- [x] `dotnet pack -c Release -o artifacts`, then restore and build `Demo/` against the packed `4.0.0`.
- [ ] Run `Demo/` against SQL Server with the packed `4.0.0`.
- [ ] Items 1 and 4 above are done (and 3, 6 and 7 before the repository is made public).
- [x] The release notes carry item 8's required production step.
