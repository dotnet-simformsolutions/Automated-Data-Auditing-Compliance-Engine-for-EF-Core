-- ---------------------------------------------------------------------------------------------
-- Database-level immutability for the audit table (SQL Server).
--
-- Simform.Data.Auditing enforces immutability at two levels already:
--
--   1. Type level    AuditEntry has init-only properties and no public setters.
--   2. EF level      AuditImmutabilityInterceptor throws if an existing entry reaches SaveChanges
--                    in a Modified or Deleted state, and AuditSetBasedWriteGuard refuses
--                    ExecuteUpdate / ExecuteDelete against AuditEntry.
--
-- Both stop accidents made through EF. Neither stops raw SQL (ExecuteSql), a compromised
-- application, a developer with a query window, or an ad-hoc UPDATE run against production. This
-- script is the layer that does, provided the precondition below holds.
--
-- PRECONDITION: THE APPLICATION'S RUNTIME PRINCIPAL MUST NOT BE A DATABASE OWNER.
--
--   Object-level DENY cannot constrain db_owner. A db_owner member can TRUNCATE the table (that
--   needs ALTER, not DELETE), or create a fresh user, add it to db_owner and EXECUTE AS it, and
--   delete everything. Both were reproduced on SQL Server 2022. EF applications are often given
--   db_owner because the same login applies migrations; split them:
--
--     * a MIGRATION principal (DDL rights) used only by the deployment pipeline, and
--     * a RUNTIME principal the application connects as: db_datareader + db_datawriter (or
--       narrower grants) plus this script. Nothing else.
--
--   Both credentials come from a secret store or environment variables, never from appsettings.
--   The script refuses to run when the runtime principal could undo it.
--
-- USAGE (run by an administrator or the deployment pipeline, never by the application itself;
-- -b stops at the first error):
--
--   sqlcmd -b -S <DB_HOST> -d <DATABASE> -v AppPrincipal="<APP_DATABASE_USER>" AuditTable="dbo.AuditEntries" -i audit-immutability.sql
--
-- $(AppPrincipal) is the DATABASE USER the application runs as (not the server login name, if
-- they differ). $(AuditTable) is the schema-qualified audit table: dbo.AuditEntries when mapped
-- with audit.ToTable("AuditEntries", "dbo") as the README shows, dbo.AuditEntry when no ToTable is
-- given. Run it after the migration that creates the table. It is idempotent.
-- ---------------------------------------------------------------------------------------------

SET NOCOUNT ON;
GO

-- 0. Preconditions ---------------------------------------------------------------------------
IF DATABASE_PRINCIPAL_ID(N'$(AppPrincipal)') IS NULL
BEGIN
    THROW 50000, N'AppPrincipal is not a user in this database. Pass the database user the application runs as.', 1;
END;

IF OBJECT_ID(N'$(AuditTable)', N'U') IS NULL
BEGIN
    THROW 50000, N'$(AuditTable) does not exist. Apply the migration that creates it first.', 1;
END;

IF IS_ROLEMEMBER(N'db_owner', N'$(AppPrincipal)') = 1
    OR IS_ROLEMEMBER(N'db_ddladmin', N'$(AppPrincipal)') = 1
    OR IS_ROLEMEMBER(N'db_securityadmin', N'$(AppPrincipal)') = 1
    OR IS_ROLEMEMBER(N'db_accessadmin', N'$(AppPrincipal)') = 1
BEGIN
    THROW 50001, N'The application principal is a member of db_owner, db_ddladmin, db_securityadmin or db_accessadmin, so it could undo these permissions (TRUNCATE, or create and impersonate another user). Use a separate migration principal and run the application with db_datareader + db_datawriter only.', 1;
END;
GO

-- Database-wide rights that would let the principal step around an object-level DENY, checked as
-- the principal itself so that rights inherited through any role count too.
DECLARE @unsafe nvarchar(1000);
DECLARE @schema sysname = OBJECT_SCHEMA_NAME(OBJECT_ID(N'$(AuditTable)'));

EXECUTE AS USER = N'$(AppPrincipal)';
SET @unsafe = CONCAT_WS(N', ',
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL') = 1 THEN N'CONTROL DATABASE' END,
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'ALTER') = 1 THEN N'ALTER DATABASE' END,
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'ALTER ANY USER') = 1 THEN N'ALTER ANY USER' END,
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'ALTER ANY ROLE') = 1 THEN N'ALTER ANY ROLE' END,
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'ALTER ANY SCHEMA') = 1 THEN N'ALTER ANY SCHEMA' END,
    CASE WHEN HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'TAKE OWNERSHIP') = 1 THEN N'TAKE OWNERSHIP' END,
    CASE WHEN HAS_PERMS_BY_NAME(@schema, N'SCHEMA', N'ALTER') = 1 THEN CONCAT(N'ALTER ON SCHEMA::', @schema) END,
    CASE WHEN HAS_PERMS_BY_NAME(@schema, N'SCHEMA', N'CONTROL') = 1 THEN CONCAT(N'CONTROL ON SCHEMA::', @schema) END);
REVERT;

IF @unsafe <> N''
BEGIN
    DECLARE @message nvarchar(2048) = CONCAT(
        N'The application principal holds rights that bypass object-level DENY: ', @unsafe,
        N'. Revoke them (they belong to the migration principal) and run this script again.');
    THROW 50002, @message, 1;
END;
GO

-- 1. A role that may append audit rows and read them back, but never change or remove them. -----
IF DATABASE_PRINCIPAL_ID(N'audit_writer') IS NULL
    CREATE ROLE audit_writer;
GO

GRANT SELECT, INSERT ON $(AuditTable) TO audit_writer;
DENY  UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON $(AuditTable) TO audit_writer;
GO

-- 2. Put the application's principal in that role. ----------------------------------------------
IF IS_ROLEMEMBER(N'audit_writer', N'$(AppPrincipal)') = 0
    ALTER ROLE audit_writer ADD MEMBER [$(AppPrincipal)];
GO

-- 3. Deny directly on the principal as well. ---------------------------------------------------
--
--    A DENY on the principal beats a GRANT inherited from any role it may later be added to (for
--    example db_datawriter). ALTER is denied because TRUNCATE TABLE needs ALTER, not DELETE;
--    TAKE OWNERSHIP because an owner can re-grant itself. CONTROL is deliberately NOT denied:
--    DENY CONTROL also denies every permission CONTROL implies, INSERT and SELECT included, which
--    would stop the application writing audit rows at all. It is never granted, and step 4 checks
--    that the principal does not hold it.
--    None of this constrains db_owner, sysadmin or dbo — hence the precondition above.
DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON $(AuditTable) TO [$(AppPrincipal)];
GO

-- 4. Verify, as the principal, that the table is now append-only for it. -----------------------
DECLARE @ok bit;

EXECUTE AS USER = N'$(AppPrincipal)';
SET @ok = CASE
    WHEN HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'INSERT') = 1
     AND HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'SELECT') = 1
     AND HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'UPDATE') = 0
     AND HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'DELETE') = 0
     AND HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'ALTER') = 0
     AND HAS_PERMS_BY_NAME(N'$(AuditTable)', N'OBJECT', N'CONTROL') = 0
    THEN 1 ELSE 0 END;
REVERT;

IF @ok = 0
BEGIN
    THROW 50003, N'Verification failed: the application principal can still change $(AuditTable), or cannot insert into it.', 1;
END;

PRINT N'$(AuditTable) is append-only for $(AppPrincipal).';
GO

-- ---------------------------------------------------------------------------------------------
-- What permissions cannot do, and the stronger options, in increasing order of assurance.
--
--   Permissions constrain the application; they do not constrain an administrator (sysadmin, dbo,
--   db_owner). If that gap matters, add tamper evidence:
--
--   A. TRIGGER      An INSTEAD OF UPDATE, DELETE trigger that raises an error. Catches sysadmin
--                   UPDATE/DELETE too, but not TRUNCATE, and is bypassable with DISABLE TRIGGER.
--
--   B. LEDGER       SQL Server 2022+ append-only ledger tables. UPDATE, DELETE and TRUNCATE are
--                   rejected for everyone, and dropping the table leaves it in the dropped-ledger
--                   history, so tampering is detectable through the database digest rather than
--                   merely forbidden — what a regulator asks for. Recommended for compliance-grade
--                   deployments. It must be chosen before the first migration: a table cannot be
--                   converted afterwards.
--
--                       CREATE TABLE dbo.AuditEntries (...) WITH (LEDGER = ON (APPEND_ONLY = ON));
--
--   C. SEPARATE DB  Move the audit table to a database the application writes to under a different,
--                   insert-only principal. Strongest separation of duties, but it gives up
--                   single-transaction atomicity with the business write unless you accept a
--                   distributed transaction. See docs/PERSISTENCE.md.
-- ---------------------------------------------------------------------------------------------
