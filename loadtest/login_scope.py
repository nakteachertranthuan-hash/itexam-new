"""Guards for the dedicated, synthetic exact reviewed 43+ migration login endpoint lab."""
import argparse
import hashlib
import os
import re
from login_ci_sql import connection_string, check_ci_sql

CATALOG = "ITExam_LoadTest_CI"
PORT = 15433
PEER = "127.0.0.1"


def arguments(description):
    cli = argparse.ArgumentParser(description=description)
    cli.add_argument("--database", required=True)
    cli.add_argument("--port", required=True, type=int)
    cli.add_argument("--runtime-sha", required=True)
    cli.add_argument("--run", required=True)
    cli.add_argument("--students", required=True, type=int)
    cli.add_argument("--mode", required=True, choices=("valid", "mixed"))
    cli.add_argument("--cohort", required=True, choices=("current10k",))
    return cli


def validate(args):
    if (args.database != CATALOG or args.port != PORT or
            not re.fullmatch(r"[0-9a-f]{40}", args.runtime_sha) or
            not re.fullmatch(r"[a-z0-9]{3,12}", args.run) or
            args.students not in (30, 100, 150) or args.mode not in ("valid", "mixed") or
            args.cohort != "current10k" or
            (args.mode == "mixed" and args.students != 30)):
        raise ValueError("Refusing non-private login fixture scope.")
    return "lt_lg_" + args.run


def synthetic_display_name(username):
    if not re.fullmatch(r"lt_lg_[a-z0-9]{3,12}_(?:s[0-9]{3}|bad)",username):
        raise ValueError("Invalid synthetic login display identity.")
    return "QA login " + username


def aggregate_hash_digest(hashes):
    # Ordered aggregate of independently salted *synthetic* fixture hashes,
    # never a raw password, identifier, hash, salt or individual fingerprint.
    return hashlib.sha256(("\n".join(hashes)+"\n").encode("ascii")).hexdigest()


def bucket_keys(user_id, identifier):
    identity = ("id:" + str(user_id)) if user_id > 0 else ("name:" + identifier.strip().lower())
    def digest(domain, value):
        return hashlib.sha256((domain + ":" + value).encode("utf-8")).hexdigest().upper()
    return (digest("account", identity), digest("pair", identity + "|" + PEER),
            digest("network", PEER), digest("network-burst", PEER))


def connect(args):
    validate(args)
    return connect_exact_runtime(args)


def connect_exact_runtime(args):
    # Exact transport/catalog/runtime proof shared by separately validated
    # student and one-teacher fixture modes; no role/fixture-scope widening.
    if args.database!=CATALOG or args.port!=PORT or not re.fullmatch(r"[0-9a-f]{40}",args.runtime_sha):
        raise ValueError("Refusing non-private exact login runtime.")
    if args.runtime_sha != os.getenv("ITEXAM_G3_RUNTIME_SHA", ""):
        raise RuntimeError("Approved runtime source does not match requested fixture.")
    # Exact reviewed private SQL-auth helper checks GitHub-hosted branch/ref,
    # ephemeral client credentials, loopback/catalog, ordered pinned schema,
    # runtime marker, least privileges, no msdb/control server, zero external rows.
    # There is deliberately no Trusted_Connection/NTLM fallback.
    import pyodbc
    connection = pyodbc.connect(connection_string(args.database, args.port), timeout=5)
    try:
        check_ci_sql(connection)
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
