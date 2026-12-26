-- READ ONLY. Use only on a private LOCAL restored clone explicitly named
-- ITExam_IdentityAudit_<unique suffix>. Do not run against shared hosting.
-- On the same dedicated connection, set a unique fixture marker:
-- EXEC sys.sp_set_session_context @key=N'ITExam.IdentityAudit.Clone', @value=N'<unique clone token>';
-- Replace the four placeholders below with independently verified exact values.
-- No row values, usernames, emails, user IDs, password hashes, or tokens are returned.
SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;
SET DEADLOCK_PRIORITY LOW;

DECLARE @ExpectedCatalog sysname = N'__EXPECTED_CLONE_CATALOG__';
DECLARE @ExpectedPrincipal sysname = N'__EXPECTED_ORIGINAL_LOGIN__';
DECLARE @ExpectedServer sysname = N'__EXPECTED_LOCAL_SERVER__';
DECLARE @ExpectedToken nvarchar(128) = N'__EXPECTED_CLONE_TOKEN__';

IF LEFT(@ExpectedCatalog,10) = N'__EXPECTED' OR LEFT(@ExpectedPrincipal,10) = N'__EXPECTED'
    OR LEFT(@ExpectedServer,10) = N'__EXPECTED' OR LEFT(@ExpectedToken,10) = N'__EXPECTED'
    THROW 51070, 'Identity inventory requires explicit private clone guards.', 1;
IF LEFT(@ExpectedCatalog, LEN(N'ITExam_IdentityAudit_')) COLLATE Latin1_General_100_BIN2
        <> N'ITExam_IdentityAudit_' COLLATE Latin1_General_100_BIN2
    OR DB_NAME() COLLATE Latin1_General_100_BIN2 <> @ExpectedCatalog COLLATE Latin1_General_100_BIN2
    THROW 51071, 'Identity inventory clone catalog mismatch.', 1;
IF ISNULL(ORIGINAL_LOGIN(),N'') COLLATE Latin1_General_100_BIN2 <> @ExpectedPrincipal COLLATE Latin1_General_100_BIN2
    THROW 51072, 'Identity inventory principal mismatch.', 1;
IF ISNULL(CONVERT(sysname, SERVERPROPERTY('ServerName')),N'') COLLATE Latin1_General_100_BIN2
       <> @ExpectedServer COLLATE Latin1_General_100_BIN2
    THROW 51073, 'Identity inventory server mismatch.', 1;
IF ISNULL(CONVERT(nvarchar(128), SESSION_CONTEXT(N'ITExam.IdentityAudit.Clone')), N'')
        COLLATE Latin1_General_100_BIN2 <> @ExpectedToken COLLATE Latin1_General_100_BIN2
    OR LEN(@ExpectedToken) < 16
    THROW 51074, 'Identity inventory clone session marker mismatch.', 1;
DECLARE @Transport nvarchar(128) = UPPER(ISNULL(CONVERT(nvarchar(128), CONNECTIONPROPERTY('net_transport')),N''));
-- LocalDB uses a local named pipe; allow that transport only when SQL itself
-- reports IsLocalDB=1. Regular SQL Server named pipes are not accepted.
IF @Transport <> N'SHARED MEMORY'
    AND NOT (@Transport = N'TCP'
        AND ISNULL(CONVERT(nvarchar(128), CONNECTIONPROPERTY('client_net_address')), N'')
            IN (N'127.0.0.1', N'::1', N'::ffff:127.0.0.1'))
    AND NOT (@Transport = N'NAMED PIPE' AND CONVERT(int,ISNULL(SERVERPROPERTY('IsLocalDB'),0)) = 1)
    THROW 51075, 'Identity inventory requires local LocalDB pipe, shared-memory or loopback connection.', 1;
IF OBJECT_ID(N'dbo.Users', N'U') IS NULL OR COL_LENGTH(N'dbo.Users', N'Username') IS NULL
    OR COL_LENGTH(N'dbo.Users', N'Email') IS NULL
    THROW 51076, 'Identity inventory schema does not match the Users identity table.', 1;

DECLARE @UsernameCollation sysname, @EmailCollation sysname;
SELECT @UsernameCollation = collation_name FROM sys.columns
WHERE object_id = OBJECT_ID(N'dbo.Users') AND name = N'Username';
SELECT @EmailCollation = collation_name FROM sys.columns
WHERE object_id = OBJECT_ID(N'dbo.Users') AND name = N'Email';

-- 1. Non-identifying database/column semantics only.
SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation')) AS DatabaseCollation,
    compatibility_level AS CompatibilityLevel, @UsernameCollation AS UsernameCollation, @EmailCollation AS EmailCollation
FROM sys.databases WHERE database_id = DB_ID();

-- 2. Aggregate row shape. ASCII space counts use DATALENGTH because SQL string
-- equality can ignore trailing spaces. LOWER counts compare bytes, not collation.
SELECT COUNT_BIG(*) AS UserRowCount,
    COUNT_BIG(CASE WHEN Username IS NULL OR LEN(LTRIM(RTRIM(Username))) = 0 THEN 1 END) AS BlankUsernameRows,
    COUNT_BIG(CASE WHEN Email IS NULL OR LEN(LTRIM(RTRIM(Email))) = 0 THEN 1 END) AS BlankEmailRows,
    COUNT_BIG(CASE WHEN DATALENGTH(Username) <> DATALENGTH(LTRIM(RTRIM(Username))) THEN 1 END) AS UsernameAsciiSpaceRows,
    COUNT_BIG(CASE WHEN DATALENGTH(Email) <> DATALENGTH(LTRIM(RTRIM(Email))) THEN 1 END) AS EmailAsciiSpaceRows,
    COUNT_BIG(CASE WHEN CONVERT(varbinary(max), Username) <> CONVERT(varbinary(max), LOWER(Username)) THEN 1 END) AS UsernameFoldChanges,
    COUNT_BIG(CASE WHEN CONVERT(varbinary(max), Email) <> CONVERT(varbinary(max), LOWER(Email)) THEN 1 END) AS EmailFoldChanges
FROM dbo.Users;

-- 3/4. Existing LOWER predicate duplicate groups and member counts, never keys.
SELECT COUNT_BIG(*) AS UsernameFoldDuplicateGroups,
    COALESCE(SUM(RowsInGroup), CONVERT(bigint,0)) AS UsernameFoldDuplicateRows
FROM (SELECT COUNT_BIG(*) AS RowsInGroup FROM dbo.Users WHERE Username IS NOT NULL
      GROUP BY LOWER(Username) HAVING COUNT_BIG(*) > 1) AS duplicate_groups;
SELECT COUNT_BIG(*) AS EmailFoldDuplicateGroups,
    COALESCE(SUM(RowsInGroup), CONVERT(bigint,0)) AS EmailFoldDuplicateRows
FROM (SELECT COUNT_BIG(*) AS RowsInGroup FROM dbo.Users WHERE Email IS NOT NULL
      GROUP BY LOWER(Email) HAVING COUNT_BIG(*) > 1) AS duplicate_groups;

-- 5. Cross-namespace ambiguity under a shared exact column collation.
-- Different column collations require explicit policy review, not a guessed
-- join collation. The dynamic statement is SELECT-only; its sole substituted
-- token is a validated, server-reported collation identifier.
IF @UsernameCollation IS NOT NULL AND @EmailCollation IS NOT NULL
    AND @UsernameCollation COLLATE Latin1_General_100_BIN2 = @EmailCollation COLLATE Latin1_General_100_BIN2
    AND EXISTS (SELECT 1 FROM sys.fn_helpcollations()
                WHERE name COLLATE Latin1_General_100_BIN2 = @UsernameCollation COLLATE Latin1_General_100_BIN2)
    AND @UsernameCollation COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^A-Za-z0-9_]%'
BEGIN
    DECLARE @sql nvarchar(max) = N';WITH u AS (
       SELECT LOWER(Username) COLLATE ' + @UsernameCollation + N' AS Norm, COUNT_BIG(*) AS RowsInGroup
       FROM dbo.Users WHERE Username IS NOT NULL GROUP BY LOWER(Username) COLLATE ' + @UsernameCollation + N'
    ), e AS (
       SELECT LOWER(Email) COLLATE ' + @UsernameCollation + N' AS Norm, COUNT_BIG(*) AS RowsInGroup
       FROM dbo.Users WHERE Email IS NOT NULL GROUP BY LOWER(Email) COLLATE ' + @UsernameCollation + N'
    ), totals AS (
       SELECT COUNT_BIG(*) AS SharedFoldGroups,
           COALESCE(SUM(CONVERT(decimal(38,0),u.RowsInGroup)*e.RowsInGroup),CONVERT(decimal(38,0),0)) AS AllAliasPairs
       FROM u JOIN e ON u.Norm=e.Norm
    ), same_account AS (
       SELECT COUNT_BIG(*) AS SameAccountPairs FROM dbo.Users
       WHERE LOWER(Username) COLLATE ' + @UsernameCollation + N' = LOWER(Email) COLLATE ' + @UsernameCollation + N'
    )
    SELECT N''shared column collation'' AS ComparisonStatus, t.SharedFoldGroups,
        t.AllAliasPairs-s.SameAccountPairs AS CrossAccountAliasPairs, s.SameAccountPairs
    FROM totals t CROSS JOIN same_account s;';
    EXEC sys.sp_executesql @sql;
END
ELSE
    SELECT N'different/unavailable column collations; exact comparison requires review' AS ComparisonStatus,
        CAST(NULL AS bigint) AS SharedFoldGroups, CAST(NULL AS decimal(38,0)) AS CrossAccountAliasPairs,
        CAST(NULL AS bigint) AS SameAccountPairs;

-- 6. Key/index metadata, not row identities.
SELECT i.name AS IndexName, i.type_desc AS IndexType, i.is_unique AS IsUnique, i.is_disabled AS IsDisabled,
    ic.key_ordinal AS KeyOrdinal, ic.is_included_column AS IsIncludedColumn, c.name AS ColumnName
FROM sys.indexes i JOIN sys.index_columns ic
    ON i.object_id=ic.object_id AND i.index_id=ic.index_id
JOIN sys.columns c ON ic.object_id=c.object_id AND ic.column_id=c.column_id
WHERE i.object_id=OBJECT_ID(N'dbo.Users') AND i.index_id>0
ORDER BY i.name, ic.key_ordinal, ic.index_column_id;
