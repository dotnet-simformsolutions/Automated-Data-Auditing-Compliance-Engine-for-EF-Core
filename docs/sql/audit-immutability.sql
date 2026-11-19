-- ---------------------------------------------------------------------------------------------
-- Database-level immutability for dbo.AuditEntries (SQL Server).
--
-- Simform.Data.Auditing enforces immutability at two levels already:
--
--   1. Type level    AuditEntry has init-only properties and no public setters.
--   2. EF level      AuditImmutabilityInterceptor throws if an existing entry reaches SaveChanges
--                    in a Modified or Deleted state, and AuditSetBasedWriteGuard refuses
--                    ExecuteUpdate / ExecuteDelete against AuditEntry.
--
-- Both stop accidents made through EF. Neither stops raw SQL (ExecuteSql), a compromised
-- application, a developer with a query window, or an ad-hoc UPDATE run against production. This script is the layer that does, and it is the
-- reason auditing is worth doing at all: a trail that the application can silently rewrite is not
-- evidence of anything.
--
-- Run this once, after the migration that creates the table, as a principal with permission to
-- grant. Adjust the role and principal names to match your deployment.
-- ---------------------------------------------------------------------------------------------

-- 1. A role that may append audit rows and read them back, but never change or remove them.
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'audit_writer' AND type = 'R')
    CREATE ROLE audit_writer;
GO

GRANT SELECT, INSERT ON dbo.AuditEntries TO audit_writer;
DENY  UPDATE, DELETE ON dbo.AuditEntries TO audit_writer;
GO

-- 2. Put the application's principal in that role.
--    Replace 'YourAppLogin' with the login your application connects as.
--
-- ALTER ROLE audit_writer ADD MEMBER [YourAppLogin];
-- GO

-- 3. Deny directly on the application principal as well.
--
--    This matters: DENY on a principal beats GRANT inherited from any role, so it holds even if the
--    same login is also in db_datawriter or db_owner. Note that SQL Server rejects GRANT/DENY on
--    the fixed roles themselves ("Cannot grant, deny or revoke permissions to or from special
--    roles"), so the deny has to name the principal, not db_datawriter.
--
--    Replace 'YourAppLogin' with the login your application connects as.
--
-- DENY UPDATE, DELETE ON dbo.AuditEntries TO [YourAppLogin];
-- GO
--
--    A sysadmin or the database owner still bypasses all of this. Permissions constrain the
--    application; they do not constrain an administrator. If that gap matters to you, use an
--    append-only ledger table (option B below), which makes tampering detectable rather than
--    merely forbidden.

-- ---------------------------------------------------------------------------------------------
-- Stronger options, in increasing order of assurance. All are production scope: none of them is
-- needed for the initial release, and each carries an operational cost worth deciding on deliberately.
--
--   A. TRIGGER      An INSTEAD OF UPDATE, DELETE trigger that raises an error. Catches sysadmin
--                   too, which permissions do not, but it is bypassable with DISABLE TRIGGER and
--                   it costs a little on every write.
--
--   B. LEDGER       SQL Server 2022+ append-only ledger tables. Tampering becomes cryptographically
--                   detectable rather than merely forbidden, which is what a regulator asks for.
--                   Requires creating the table as a ledger table up front — it cannot be switched
--                   on afterwards — so decide before the first migration, not after.
--
--                       CREATE TABLE dbo.AuditEntries (...) WITH (LEDGER = ON (APPEND_ONLY = ON));
--
--   C. SEPARATE DB  Move the audit table to a database the application writes to under a different,
--                   insert-only principal. Strongest separation of duties, but it gives up
--                   single-transaction atomicity with the business write unless you accept a
--                   distributed transaction. That is a real trade-off, not a free upgrade: see
--                   docs/PERSISTENCE.md.
-- ---------------------------------------------------------------------------------------------

-- ---------------------------------------------------------------------------------------------
-- Verification: every statement below must fail once the script has been applied.
-- ---------------------------------------------------------------------------------------------
-- UPDATE dbo.AuditEntries SET UserId = 'tampered' WHERE Id = '<some id>';
-- DELETE FROM dbo.AuditEntries WHERE Id = '<some id>';
