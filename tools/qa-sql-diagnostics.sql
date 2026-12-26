SET NOCOUNT ON;
IF DB_NAME() COLLATE Latin1_General_100_BIN2 <> N'nhtuymh5_test_ai'
    THROW 50001, 'Wrong database; diagnostic stopped.', 1;
SELECT DB_NAME() AS [Catalog], CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS [ProductVersion],
       CONVERT(nvarchar(128), SERVERPROPERTY('Edition')) AS [Edition],
       (SELECT compatibility_level FROM sys.databases WHERE database_id=DB_ID()) AS [CompatibilityLevel];
SELECT s.name AS [SchemaName],t.name AS [TableName] FROM sys.tables t JOIN sys.schemas s ON t.schema_id=s.schema_id
WHERE s.name=N'dbo' AND t.name IN (N'__MigrationHistory',N'Exams',N'ExamAttempts',N'ExamAttemptAnswers',
 N'PracticeDriveJobs',N'ExamPracticeCaptureJobs',N'ExamPracticeArtifacts',N'StudentPractices',N'Users',N'StudentSessions',N'ASPStateTempSessions')
ORDER BY t.name;
SELECT COUNT_BIG(*) AS [UserTableCount] FROM sys.tables WHERE is_ms_shipped=0;
SELECT COL_LENGTH(N'dbo.Exams',N'AllowStudentViewResult') AS [ResultPolicyBytes],
       COL_LENGTH(N'dbo.ExamAttemptAnswers',N'AnswerRevision') AS [AnswerRevisionBytes];
IF OBJECT_ID(N'dbo.__MigrationHistory',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT MigrationId,ContextKey,ProductVersion FROM dbo.__MigrationHistory ORDER BY ContextKey,MigrationId';
IF OBJECT_ID(N'dbo.Users',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''Users'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.Users';
IF OBJECT_ID(N'dbo.ExamAttempts',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''ExamAttempts'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.ExamAttempts';
IF OBJECT_ID(N'dbo.PracticeDriveJobs',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''PracticeDriveJobs'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.PracticeDriveJobs';
IF OBJECT_ID(N'dbo.ExamPracticeCaptureJobs',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''ExamPracticeCaptureJobs'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.ExamPracticeCaptureJobs';
IF OBJECT_ID(N'dbo.ExamPracticeArtifacts',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''ExamPracticeArtifacts'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.ExamPracticeArtifacts';
IF OBJECT_ID(N'dbo.StudentPractices',N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT N''StudentPractices'' AS [TableName],COUNT_BIG(*) AS [RowCount] FROM dbo.StudentPractices';
