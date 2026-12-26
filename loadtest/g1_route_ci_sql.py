"""Exact G1 route lab SQL auth. No integrated or remote fallback; stdlib guard testable offline."""
import hashlib
import os
import pathlib
import re

EXPECTED = {
    "GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted", "LAB_RUNNER_ENV": "github-hosted",
    "RUNNER_OS": "Windows", "GITHUB_REPOSITORY": "nakteachertranthuan-hash/itexam-new",
    "GITHUB_REF": "refs/heads/refactor/technical-audit-g1-route-lab", "GITHUB_EVENT_NAME": "push",
}
CATALOG, PORT = "ITExam_LoadTest_CI", 15433
MIGRATION_PREFIX = (
    "202611130411486_InitialItExamV2Schema",
    "202611170333279_AddExamAccessCode",
    "202611171843000_AddStudentPracticeGrading",
    "202611200403091_AddSubjectAndTeacherClassScope",
    "202611250226060_AddExamQuestionMatrix",
    "202611250234240_AddAttemptAnswerMaxScore",
    "202611250449082_AddExamSchoolAssignmentAudit",
    "202611250800000_AddExamPracticeArtifacts",
    "202611251700000_AddUserActivationCode",
    "202611260205000_AddStudentClassHistoryAndClassSnapshots",
    "202611260230000_AddLessonLearningPathAndQuiz",
    "202611260430000_AddUserAvatarKey",
    "202611260520000_AddPasswordResetTokens",
    "202611260830000_AddExamAttemptAnswerIsFlagged",
    "202611260930000_AddStudentWrongQuestionProgress",
    "202611261015000_AddQuestionIssueReports",
    "202611261130000_AddStudentLessonNotes",
    "202611261200000_AddLoginDeviceTransfers",
    "202611270010000_AddStudentPracticeImages",
    "202611270020000_AddStudentPracticeWorkspaceOpenId",
    "202611280010000_AddPracticeStorageV2",
    "202611280020000_AddPracticeGradingGrants",
    "202611290010000_AddUserGoogleLinkPromptHandled",
    "202612030010000_AddExamAttemptQuestionSnapshot",
    "202612050010000_AddExamAttemptTeacherGrade",
    "202612050020000_AddExamPracticeDriveLock",
    "202612050030000_AddExamPracticeVerification",
    "202612050040000_AddExamAttemptVoid",
    "202612050050000_SyncLinkedGoogleAccountEmails",
    "202612061913297_AddExamPracticeCaptureOutbox",
    "202612071745000_AddPracticeInstructionFile",
    "202612071746000_AddUploadedStarterTemplates",
    "202612090010000_EnforceUniqueActiveExamAttempt",
    "202612091556146_AddPracticeDriveQueue",
    "202612100010000_ExpandExamScorePrecision",
    "202612100430000_AddLessonLock",
    "202612101500000_AddClassMaxStudents",
    "202612140443520_AddInteractiveHtmlLessons",
    "202612140456100_AddStudentLessonCheckpoints",
    "202612140500420_AddVideoLessons",
    "202612240243030_AddExamFocusMonitoring",
    "202612250000000_AddExamResultPolicyAndAnswerRevision",
    "202612260815000_AddLocalLoginThrottle",
)

def require(condition, message="Refusing non-isolated G1 route SQL scope."):
    if not condition:
        raise ValueError(message)

def connection_string(database, port, *, drive=False, proof=False, env=None):
    env = os.environ if env is None else env
    login, password = env.get("ITEXAM_CI_SQL_LOGIN", ""), env.get("ITEXAM_CI_SQL_PASSWORD", "")
    require(env.get("ITEXAM_CI_SQL_AUTH") == "1" and all(env.get(k) == v for k, v in EXPECTED.items())
            and database == CATALOG and port == PORT and not drive
            and login in (("ITExamLabClient", "ITExamLabWeb") if proof else ("ITExamLabClient",))
            and re.fullmatch(r"Qa!9[A-F0-9]{64}", password) is not None
            and re.fullmatch(r"[0-9a-f]{40}", env.get("ITEXAM_G1_RUNTIME_SHA", "")) is not None
            and re.fullmatch(r"[0-9a-f]{64}", env.get("ITEXAM_G1_IDS_SHA256", "")) is not None)
    return (f"DRIVER={{ODBC Driver 18 for SQL Server}};SERVER=tcp:127.0.0.1,{PORT};"
            f"DATABASE={CATALOG};Encrypt=yes;TrustServerCertificate=yes;"
            f"UID={login};PWD={password};Trusted_Connection=no;")

def validate_ids(ids):
    require(43 <= len(ids) <= 128 and tuple(ids[:43]) == MIGRATION_PREFIX
            and all(re.fullmatch(r"[0-9]{15}_[A-Za-z0-9_]+", x) for x in ids)
            and sorted(set(ids)) == list(ids), "Exact historical/G1 migration IDs invalid.")
    return tuple(ids)

def reviewed_ids(env=None):
    env = os.environ if env is None else env
    root = pathlib.Path(env.get("RUNNER_TEMP", "")).resolve()
    require(root.is_dir() and bool(env.get("RUNNER_TEMP")), "Missing private runner temp.")
    path = pathlib.Path(env.get("ITEXAM_G1_IDS_FILE", "")).resolve()
    require(path == root / "itexam-g1-route-pinned" / "schema" / "migration-ids.txt"
            and path.is_file() and not path.is_symlink() and path.stat().st_size <= 32768,
            "Pinned IDs file location invalid.")
    data = path.read_bytes()
    require(hashlib.sha256(data).hexdigest() == env.get("ITEXAM_G1_IDS_SHA256"), "Pinned ID bytes mismatch.")
    return validate_ids(data.decode("utf-8-sig").splitlines())

def check_ci_sql(connection, *, allow_drawio=False):
    env = os.environ
    # Validate the caller before executing metadata queries on the already opened scoped connection.
    connection_string(CATALOG, PORT, proof=True)
    expected = reviewed_ids()
    cursor = connection.cursor()
    row = cursor.execute("""SELECT DB_NAME(), ORIGINAL_LOGIN(), SUSER_SNAME(), USER_NAME(),
       CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')),
       CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')),
       CONVERT(varchar(32),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')),
       CONVERT(varchar(40),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha')),
       IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'), IS_MEMBER('db_datareader'), IS_MEMBER('db_datawriter'),
       IS_MEMBER('db_ddladmin'), CONVERT(int,SERVERPROPERTY('IsLocalDB')), CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
       CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly')), HAS_DBACCESS(N'msdb'),
       HAS_PERMS_BY_NAME(NULL,NULL,'CONTROL SERVER'),
       (SELECT COUNT_BIG(*) FROM dbo.PracticeDriveJobs)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeCaptureJobs)
        +(SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeArtifacts),
       OBJECT_ID(N'dbo.ASPStateTempSessions',N'U'),
       OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U'),
       COL_LENGTH(N'dbo.ExamAttemptAnswers',N'AnswerRevision'),
       COL_LENGTH(N'dbo.StudentPractices',N'WorkspaceOpenId'),
       (SELECT compatibility_level FROM sys.databases WHERE name=DB_NAME()),
       (SELECT COUNT_BIG(*) FROM dbo.StudentPractices WHERE AppType<>4 OR
        NULLIF(CloudFileId,'') IS NOT NULL OR PermissionId IS NOT NULL)""").fetchone()
    login = env["ITEXAM_CI_SQL_LOGIN"]
    require(tuple(row[:8]) == (CATALOG, login, login, login, "127.0.0.1", "SQL", "isolated-staging", env["ITEXAM_G1_RUNTIME_SHA"])
            and tuple(row[8:16]) == (0,0,1,1,0,0,16,0) and row[16] in (0,None)
            and tuple(row[17:19]) == (0,0) and row[19] is not None and row[20] is not None
            and row[21] == 8 and row[22] == 16 and row[23] == 130 and row[24] == 0,
            "Effective G1 scoped SQL auth, schema or zero-external state mismatch.")
    if not allow_drawio:
        require(cursor.execute("SELECT COUNT_BIG(*) FROM dbo.StudentPractices").fetchval() == 0, "Unexpected pre-probe practice rows.")
    actual = tuple(r[0] for r in cursor.execute("SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration' ORDER BY MigrationId"))
    require(actual == expected and cursor.execute("SELECT COUNT_BIG(*) FROM dbo.__MigrationHistory").fetchval() == len(expected),
            "Live SQL exact migration manifest mismatch.")
    require(len(actual) == 47 and actual[-4:] == (
        "202612261515000_AddSubmittedViewerVerification",
        "202612261525000_AddPracticeDrawingUploadOutbox",
        "202612261535000_AddPracticeWriterIntentJournal",
        "202612261545000_AddWrongPracticeSnapshotIdentity",
    ), "Reviewed current47 migration tail mismatch.")
    additions = cursor.execute("""SELECT (SELECT COUNT_BIG(*) FROM dbo.PracticeDrawingUploadIntents),
        (SELECT COUNT_BIG(*) FROM dbo.PracticeWriterIntents),
        COL_LENGTH(N'dbo.StudentWrongQuestionProgresses',N'LastPracticedSnapshotAnswerId'),
        HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY LOGIN')""").fetchone()
    require(tuple(additions) == (0,0,4,0), "Current47 additional scope or privilege mismatch.")
    authmeta = {r[0]:(r[1],r[2],r[3]) for r in cursor.execute("""SELECT COLUMN_NAME,DATA_TYPE,CHARACTER_MAXIMUM_LENGTH,COLLATION_NAME
       FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=N'dbo' AND TABLE_NAME=N'Users'
       AND COLUMN_NAME IN(N'SecurityStamp',N'ActiveSessionStamp',N'Username')""")}
    require(authmeta.get("SecurityStamp", ("",0,None))[:2] == ("varchar",64)
            and authmeta.get("ActiveSessionStamp", ("",0,None)) == authmeta["SecurityStamp"]
            and bool(authmeta["SecurityStamp"][2]) and authmeta.get("Username", ("",0,None))[:2] == ("nvarchar",100),
            "Auth stamp/username schema or collation mismatch.")
    metadata = {r[0]:(r[1],r[2],bool(r[3])) for r in cursor.execute("""SELECT c.name,t.name,c.max_length,c.is_nullable
       FROM sys.columns c JOIN sys.types t ON t.user_type_id=c.user_type_id
       WHERE c.object_id=OBJECT_ID(N'dbo.LocalLoginThrottleBuckets')
       AND c.name IN(N'BucketKey',N'ExpiresAtUtc',N'AttemptCount')""")}
    require(metadata.get("BucketKey") == ("char",64,False) and metadata.get("AttemptCount") == ("int",4,False)
            and metadata.get("ExpiresAtUtc", ("",0,True))[0] == "datetime2" and not metadata["ExpiresAtUtc"][2],
            "Shared throttle table shape mismatch.")
    return {"result":"PASS","catalog":CATALOG,"login":login,"host":"127.0.0.1","marker":"isolated-staging",
            "runtimeSha":env["ITEXAM_G1_RUNTIME_SHA"],"migrationCount":len(actual),"migrationIdsMatch":True,
            "nonAdmin":True,"zeroExternalRows":True}

def test_applock(connection):
    # Verify normal scoped SQL public permission; no persistent lock nor domain write.
    cursor = connection.cursor()
    row = cursor.execute("""SET NOCOUNT ON; BEGIN TRAN;
        DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=N'ITExam.G1.RouteScopeProof',
        @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=2000;
        ROLLBACK TRAN; SELECT @result;""").fetchone()
    require(row is not None and int(row[0]) >= 0, "Scoped app lock permission unavailable.")
