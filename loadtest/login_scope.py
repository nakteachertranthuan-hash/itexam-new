"""Guards for the dedicated, synthetic 43-migration login endpoint lab."""
import argparse
import hashlib
import os
import re

CATALOG = "ITExam_LoadTest_CI"
PORT = 15433
THROTTLE_MIGRATION = "202612260815000_AddLocalLoginThrottle"
CONTEXT = "itexam_v2.Migrations.Configuration"
PEER = "127.0.0.1"


def arguments(description):
    cli = argparse.ArgumentParser(description=description)
    cli.add_argument("--database", required=True)
    cli.add_argument("--port", required=True, type=int)
    cli.add_argument("--runtime-sha", required=True)
    cli.add_argument("--run", required=True)
    cli.add_argument("--students", required=True, type=int)
    cli.add_argument("--mode", required=True, choices=("valid", "mixed"))
    return cli


def validate(args):
    if (args.database != CATALOG or args.port != PORT or
            not re.fullmatch(r"[0-9a-f]{40}", args.runtime_sha) or
            not re.fullmatch(r"[a-z0-9]{3,12}", args.run) or
            args.students not in (30, 100, 150) or args.mode not in ("valid", "mixed") or
            (args.mode == "mixed" and args.students != 30)):
        raise ValueError("Refusing non-private login fixture scope.")
    return "lt_lg_" + args.run


def bucket_keys(user_id, identifier):
    identity = ("id:" + str(user_id)) if user_id > 0 else ("name:" + identifier.strip().lower())
    def digest(domain, value):
        return hashlib.sha256((domain + ":" + value).encode("utf-8")).hexdigest().upper()
    return (digest("account", identity), digest("pair", identity + "|" + PEER),
            digest("network", PEER), digest("network-burst", PEER))


def connect(args):
    validate(args)
    expected = os.environ.get("LAB_EXPECTED_NAME", "")
    if not re.fullmatch(r"[A-Za-z0-9-]{1,15}\\ITExamLabClient", expected, re.I):
        raise RuntimeError("Missing restricted lab client identity.")
    import pyodbc
    connection = pyodbc.connect(
        "DRIVER={ODBC Driver 18 for SQL Server};SERVER=tcp:127.0.0.1,15433;"
        "DATABASE=ITExam_LoadTest_CI;Trusted_Connection=yes;Encrypt=yes;TrustServerCertificate=yes",
        timeout=5,
    )
    try:
        cursor = connection.cursor()
        r = cursor.execute("""
            SELECT DB_NAME(),ORIGINAL_LOGIN(),SUSER_SNAME(),
                CONVERT(varchar(48),CONNECTIONPROPERTY('local_net_address')),
                CONVERT(varchar(20),CONNECTIONPROPERTY('auth_scheme')),
                CONVERT(varchar(32),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.LoadTest')),
                CONVERT(varchar(40),(SELECT value FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.RuntimeSourceSha')),
                IS_SRVROLEMEMBER('sysadmin'),IS_MEMBER('db_owner'),IS_MEMBER('db_datareader'),
                IS_MEMBER('db_datawriter'),IS_MEMBER('db_ddladmin'),
                CONVERT(int,SERVERPROPERTY('IsLocalDB')),CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
                CONVERT(nvarchar(128),SERVERPROPERTY('Edition')),CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')),
                OBJECT_ID(N'dbo.ASPStateTempSessions',N'U'),OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U'),
                (SELECT COUNT_BIG(*) FROM dbo.PracticeDriveJobs)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeCaptureJobs)+
                (SELECT COUNT_BIG(*) FROM dbo.PracticeDriveFolders)+(SELECT COUNT_BIG(*) FROM dbo.ExamPracticeArtifacts)+
                (SELECT COUNT_BIG(*) FROM dbo.StudentPractices)
        """).fetchone()
        if not (r and r[0] == CATALOG and r[1].casefold() == expected.casefold()
                and r[2].casefold() == expected.casefold() and r[3] == PEER and r[4] == "NTLM"
                and r[5] == "isolated-staging" and r[6] == args.runtime_sha
                and tuple(r[7:14]) == (0, 0, 1, 1, 0, 0, 16)
                and r[14].startswith("Express") and r[15] == "SQLEXPRESS"
                and r[16] is not None and r[17] is not None and r[18] == 0):
            raise RuntimeError("Private login SQL scope proof failed.")
        migrations = cursor.execute(
            "SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=? ORDER BY MigrationId", CONTEXT).fetchall()
        if len(migrations) != 43 or migrations[-1][0] != THROTTLE_MIGRATION:
            raise RuntimeError("Unexpected exact G1 migration history.")
        return connection
    except BaseException:
        connection.close()
        raise


def baseline(cursor):
    counts = cursor.execute("""SELECT
        (SELECT COUNT_BIG(*) FROM dbo.ExamAttempts),
        (SELECT COUNT_BIG(*) FROM dbo.ExamAttemptAnswers),
        (SELECT COUNT_BIG(*) FROM dbo.LoginTransferRequests),
        (SELECT COUNT_BIG(*) FROM dbo.ASPStateTempSessions)
        """).fetchone()
    network, burst = bucket_keys(0, "")[2:]
    buckets = [int(cursor.execute(
        "SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=?),0)", key
    ).fetchone()[0]) for key in (network, burst)]
    return dict(attempts=int(counts[0]), answers=int(counts[1]), transfers=int(counts[2]),
                sqlSessions=int(counts[3]), network=buckets[0], burst=buckets[1])
