"""Experimental GitHub-hosted SQL auth. Integrated is always default."""
import os
import re

def connection_string(database, port, *, drive=False, proof=False, env=None):
    env = os.environ if env is None else env
    base = (f"DRIVER={{ODBC Driver 18 for SQL Server}};SERVER=tcp:127.0.0.1,{port};"
            f"DATABASE={database};Encrypt=yes;TrustServerCertificate=yes;")
    opt = env.get("ITEXAM_CI_SQL_AUTH")
    if opt is None:
        return base + "Trusted_Connection=yes;"
    expected = {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted",
                "RUNNER_OS": "Windows", "GITHUB_REPOSITORY": "nakteachertranthuan-hash/itexam-new",
                "GITHUB_REF": "refs/heads/lab/itexam-ci-login-pinned-schema", "GITHUB_EVENT_NAME": "push"}
    login = env.get("ITEXAM_CI_SQL_LOGIN", "")
    pw = env.get("ITEXAM_CI_SQL_PASSWORD", "")
    if (opt != "1" or any(env.get(k) != v for k,v in expected.items())
            or database != "ITExam_LoadTest_CI" or port != 15433 or drive
            or login not in (("ITExamLabClient", "ITExamLabWeb") if proof else ("ITExamLabClient",))
            or not re.fullmatch(r"Qa!9[A-F0-9]{64}", pw)):
        raise ValueError("Refusing invalid disposable CI SQL authentication scope.")
    return base + "UID=" + login + ";PWD=" + pw + ";Trusted_Connection=no;"

def check_ci_sql(connection):
    """Additional effective auth/privilege guard; ordinary integrated path unchanged."""
    if os.getenv("ITEXAM_CI_SQL_AUTH") is None:
        return
    r = connection.cursor().execute("""SELECT DB_NAME(), ORIGINAL_LOGIN(), SUSER_SNAME(),
        CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')),
        CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')),
        CONVERT(varchar(32),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')),
        IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'), IS_MEMBER('db_datareader'), IS_MEMBER('db_datawriter'),
        IS_MEMBER('db_ddladmin'), CONVERT(int,SERVERPROPERTY('IsLocalDB')),
        CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
        CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly')),
        HAS_DBACCESS(N'msdb'), HAS_PERMS_BY_NAME(NULL,NULL,'CONTROL SERVER'),
        (SELECT COUNT_BIG(*) FROM dbo.PracticeDriveJobs)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeCaptureJobs)
          +(SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeArtifacts)
          +(SELECT COUNT_BIG(*) FROM dbo.StudentPractices),
        OBJECT_ID(N'dbo.ASPStateTempSessions',N'U')""").fetchone()
    login = os.environ["ITEXAM_CI_SQL_LOGIN"]
    if (tuple(r[:6]) != ("ITExam_LoadTest_CI",login,login,"127.0.0.1","SQL","isolated-staging")
        or tuple(r[6:14]) != (0,0,1,1,0,0,16,0) or r[14] not in (0,None)
        or tuple(r[15:17]) != (0,0) or r[17] is None):
        raise ValueError("Disposable CI SQL effective login, scope, isolation or permissions invalid.")
