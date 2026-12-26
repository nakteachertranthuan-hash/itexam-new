-- READ-ONLY, isolated QA/synthetic only. Never use against a production catalog.
-- Bind @ExpectedCatalog nvarchar(128), @ExpectedPrincipal nvarchar(128),
-- and @EnvironmentKind nvarchar(16) as native SqlCommand parameters.
-- Do not use sqlcmd -v, interpolate literals, or derive expectations from the connection.
-- Single batch; no GO, dynamic SQL, caller values as SQL identifiers, DDL or DML.
SET NOCOUNT ON;
SET LOCK_TIMEOUT 5000;
SET DEADLOCK_PRIORITY LOW;

IF @EnvironmentKind IS NULL OR NOT (
    (@EnvironmentKind COLLATE Latin1_General_100_BIN2 = N'QA' AND DATALENGTH(@EnvironmentKind) = 4) OR
    (@EnvironmentKind COLLATE Latin1_General_100_BIN2 = N'SYNTHETIC' AND DATALENGTH(@EnvironmentKind) = 18)
)
    THROW 51000, 'Explicit isolated QA or synthetic environment required.', 1;

IF @ExpectedCatalog IS NULL OR DATALENGTH(@ExpectedCatalog) = 0
   OR DATALENGTH(@ExpectedCatalog) > 256
   OR LOWER(@ExpectedCatalog) IN (N'master', N'model', N'msdb', N'tempdb')
   OR ISNULL(DB_NAME(), N'') COLLATE Latin1_General_100_BIN2 <> @ExpectedCatalog COLLATE Latin1_General_100_BIN2
   OR DATALENGTH(DB_NAME()) <> DATALENGTH(@ExpectedCatalog)
    THROW 51001, 'Unexpected catalog; no inventory run.', 1;

IF @ExpectedPrincipal IS NULL OR DATALENGTH(@ExpectedPrincipal) = 0
   OR DATALENGTH(@ExpectedPrincipal) > 256
   OR ISNULL(USER_NAME(), N'') COLLATE Latin1_General_100_BIN2 <> @ExpectedPrincipal COLLATE Latin1_General_100_BIN2
   OR DATALENGTH(USER_NAME()) <> DATALENGTH(@ExpectedPrincipal)
    THROW 51002, 'Unexpected database principal; no inventory run.', 1;

IF OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
    THROW 51003, 'Missing EF migration history.', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory) <> 42
   OR (SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory
       WHERE ContextKey = N'itexam_v2.Migrations.Configuration') <> 42
   OR NOT EXISTS (
       SELECT 1 FROM dbo.__MigrationHistory
       WHERE MigrationId = N'202612250000000_AddExamResultPolicyAndAnswerRevision'
         AND ContextKey = N'itexam_v2.Migrations.Configuration'
   )
   OR (SELECT MAX(MigrationId) FROM dbo.__MigrationHistory) <> N'202612250000000_AddExamResultPolicyAndAnswerRevision'
    THROW 51004, 'Expected phase-1 history count/context/latest; no inventory run.', 1;

-- Verify recent SQL2016-compatible schema. Missing/inaccessible columns fail closed.
IF COL_LENGTH(N'dbo.ExamAttempts', N'ExpiresAt') IS NULL
   OR COL_LENGTH(N'dbo.ExamAttemptAnswers', N'AnswerRevision') IS NULL
   OR COL_LENGTH(N'dbo.ExamPracticeArtifacts', N'DriveVerifiedAtUtc') IS NULL
   OR COL_LENGTH(N'dbo.ExamPracticeArtifacts', N'DriveVerifiedModifiedUtc') IS NULL
   OR COL_LENGTH(N'dbo.ExamFocusEvents', N'OccurredAtUtc') IS NULL
   OR COL_LENGTH(N'dbo.PracticeDriveJobs', N'CreatedAtUtc') IS NULL
   OR COL_LENGTH(N'dbo.ExamPracticeCaptureJobs', N'LeaseUntilUtc') IS NULL
   OR COL_LENGTH(N'dbo.StudentPractices', N'EditExpiresAt') IS NULL
    THROW 51005, 'Incomplete or inaccessible phase-1 schema; no inventory run.', 1;

-- The connection identity was checked but identifiers are not included in output.
SELECT CAST(1 AS bit) AS CatalogAndPrincipalVerified,
       @EnvironmentKind AS EnvironmentKind,
       CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)) AS SqlVersion,
       SYSDATETIMEOFFSET() AS SqlLocalWithOffset,
       SYSUTCDATETIME() AS SqlUtcNow,
       DATEPART(TZOFFSET, SYSDATETIMEOFFSET()) AS CurrentSqlOffsetMinutes;

-- Metadata only: a datetime/datetime2 type or UTC-like column name is not provenance evidence.
SELECT s.name AS SchemaName, t.name AS TableName, c.name AS ColumnName,
       ty.name AS TypeName, c.scale AS Scale, c.is_nullable AS IsNullable,
       dc.definition AS DefaultExpression
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.system_type_id = c.system_type_id AND ty.user_type_id = ty.system_type_id
LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
WHERE t.is_ms_shipped = 0 AND ty.name IN
    ('date','time','datetime','datetime2','smalldatetime','datetimeoffset')
ORDER BY s.name, t.name, c.column_id;

-- Fixed aggregate-only anomaly candidates. No IDs, individual timestamps or data payloads emitted.
SELECT COUNT_BIG(*) AS AttemptRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN ExpiresAt < StartTime THEN 1 ELSE 0 END)),0) AS ExpiryBeforeStart,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN SubmitTime < StartTime THEN 1 ELSE 0 END)),0) AS SubmitBeforeStart,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN DATEDIFF_BIG(second, ExpiresAt, SubmitTime) > 30 THEN 1 ELSE 0 END)),0) AS SubmitBeyondGraceCandidates,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN StartTime < '20000101' OR StartTime >= '21000101'
                             OR ExpiresAt < '20000101' OR ExpiresAt >= '21000101' THEN 1 ELSE 0 END)),0) AS OutsideCandidateRange
FROM dbo.ExamAttempts;

SELECT COUNT_BIG(*) AS AnswerRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN a.Id IS NULL THEN 1 ELSE 0 END)),0) AS MissingAttemptCandidates,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN r.UpdatedAt < a.StartTime THEN 1 ELSE 0 END)),0) AS AnswerUpdatedBeforeStart,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN r.ManualGradedAt < a.StartTime THEN 1 ELSE 0 END)),0) AS ManualGradeBeforeStart
FROM dbo.ExamAttemptAnswers r
LEFT JOIN dbo.ExamAttempts a ON a.Id = r.AttemptId;

SELECT COUNT_BIG(*) AS FocusRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN OccurredAtUtc > DATEADD(minute,5,SYSUTCDATETIME())
                  THEN 1 ELSE 0 END)),0) AS FutureUtcCandidates
FROM dbo.ExamFocusEvents;

SELECT COUNT_BIG(*) AS ArtifactRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN UpdatedAt < CreatedAt THEN 1 ELSE 0 END)),0) AS UpdatedBeforeCreate,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN CapturedAt < CreatedAt OR DriveLockedAt < CreatedAt
                   THEN 1 ELSE 0 END)),0) AS CaptureOrLockBeforeCreate,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN DriveVerifiedAtUtc IS NOT NULL AND DriveLockedAt IS NULL
                   THEN 1 ELSE 0 END)),0) AS VerifiedWithoutLockCandidates,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN DriveVerifiedModifiedUtc > DriveVerifiedAtUtc
                   THEN 1 ELSE 0 END)),0) AS DriveModifiedAfterVerificationUtcCandidates
FROM dbo.ExamPracticeArtifacts;

SELECT COUNT_BIG(*) AS PracticeRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN EditExpiresAt < CreatedAt OR ClosedOrSubmittedAt < CreatedAt
                   THEN 1 ELSE 0 END)),0) AS PracticeTimeOrderCandidates
FROM dbo.StudentPractices;

SELECT COUNT_BIG(*) AS PracticeQueueRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN LeaseUntilUtc < CreatedAtUtc OR FailedAtUtc < CreatedAtUtc
                   THEN 1 ELSE 0 END)),0) AS UtcQueueOrderCandidates
FROM dbo.PracticeDriveJobs;

SELECT COUNT_BIG(*) AS CaptureQueueRows,
       COALESCE(SUM(CONVERT(bigint, CASE WHEN LeaseUntilUtc < AvailableAtUtc
                   THEN 1 ELSE 0 END)),0) AS LeaseBeforeAvailableCandidates
FROM dbo.ExamPracticeCaptureJobs;

-- A nonzero candidate is a prompt for investigation, not a conversion instruction.
-- This inventory never proves historical timezone or source-host identity.
