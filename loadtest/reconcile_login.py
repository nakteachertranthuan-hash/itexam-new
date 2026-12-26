"""Reconcile aggregate HTTP login outcomes and exact synthetic SQL sessions, no writes."""
import json
import math
import re
from pathlib import Path
from login_scope import arguments, validate, connect, baseline, bucket_keys, legacy_indices, aggregate_hash_digest, synthetic_display_name


def metric(summary, name, key):
    item = summary.get("metrics", {}).get(name)
    if not isinstance(item, dict):
        raise ValueError("Missing aggregate login metric: " + name)
    fields = item.get("values", item)
    value = fields.get(key)
    # Pinned k6 legacy summary-export uses "value" for Rate, while
    # newer summary layouts use values.rate. Never use Counter rate.
    if value is None and key == "rate":
        value = fields.get("value")
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
        raise ValueError("Invalid aggregate login metric: " + name)
    return value


def check_summary(summary, students, mode):
    expected_denied = 24 if mode == "mixed" else 0
    expected = dict(login_ready_count=students + expected_denied, valid_login_started=students,
                    valid_login_post_ok=students, valid_login_protected_ok=students, valid_login_identity_ok=students,
                    iterations=students + expected_denied)
    if expected_denied:
        expected.update(denied_login_started=24, denied_login_post_ok=24, denied_login_protected_ok=24)
    for name, count in expected.items():
        if metric(summary, name, "count") != count:
            raise ValueError("Aggregate count mismatch: " + name)
    if metric(summary, "login_fixture_failure", "rate") != 0 or metric(summary, "valid_login_success", "rate") != 1:
        raise ValueError("Login fixture or valid-session claims failed.")
    if expected_denied and metric(summary, "denied_login_success", "rate") != 1:
        raise ValueError("Denied-session claims failed.")
    result = {}
    for name in ("valid_login_post_ms", "valid_login_flow_ms", "login_protected_get_ms"):
        result[name] = {k: metric(summary, name, k) for k in ("med", "p(95)", "p(99)")}
    if expected_denied:
        for name in ("denied_login_post_ms", "denied_login_flow_ms"):
            result[name] = {k: metric(summary, name, k) for k in ("med", "p(95)", "p(99)")}
    return result


def reconcile(args):
    prefix = validate(args)
    fixture = json.loads(Path(args.fixture).read_text(encoding="utf-8-sig"))
    summary = json.loads(Path(args.summary).read_text(encoding="utf-8-sig"))
    if (fixture.get("QA_PREFIX"), fixture.get("STUDENTS"), fixture.get("LOGIN_MODE"), fixture.get("LOGIN_COHORT"), fixture.get("runtimeSha")) != (
            prefix, args.students, args.mode, args.cohort, args.runtime_sha):
        raise ValueError("Exact fixture provenance mismatch.")
    before = fixture["baseline"]
    if set(before) != {"attempts", "answers", "transfers", "sqlSessions", "network", "burst"} or             before["network"] != 0 or before["burst"] != 0:
        raise ValueError("Invalid clean fixture baseline.")
    legacy = set(legacy_indices(args.students,args.cohort))
    if (fixture.get("initialLegacyCount") != len(legacy) or
            not re.fullmatch(r"[0-9a-f]{64}", fixture.get("currentHashAggregate", "")) or
            not re.fullmatch(r"[0-9a-f]{64}", fixture.get("legacyHashAggregate", ""))):
        raise ValueError("Invalid exact cohort hash baseline.")
    latency = check_summary(summary, args.students, args.mode)
    connection = connect(args)
    try:
        cursor = connection.cursor()
        # Only internally inspect synthetic identities to prove the exact expected set;
        # do not print or persist any username, user ID, stamp or hash value.
        rows = cursor.execute("""
            SELECT u.Id,u.Username,CASE WHEN u.Role=3 AND u.IsActive=1 AND
                u.SchoolId=s.Id AND u.ClassId IS NOT NULL AND u.ActiveSessionStamp=u.SecurityStamp
                AND u.ActiveSessionLastActivityAt IS NOT NULL AND LEFT(u.PasswordHash,7)='600000.'
                THEN 1 ELSE 0 END,u.PasswordHash,u.FullName
            FROM dbo.Users u JOIN dbo.Schools s ON s.Id=u.SchoolId
            WHERE s.SchoolCode=? AND LEFT(u.Username,LEN(?))=?
            """, prefix, prefix + "_s", prefix + "_s").fetchall()
        names = {row[1] for row in rows}
        expected = {f"{prefix}_s{i+1:03}" for i in range(args.students)}
        if names != expected or len(rows) != args.students or any(row[2] != 1 or row[4] != synthetic_display_name(row[1]) for row in rows):
            raise RuntimeError("Admitted user/session/upgrade reconciliation failed.")
        ordered = sorted(rows,key=lambda row:row[1])
        latest = [row[3] for row in ordered]
        if len(set(latest)) != args.students:
            raise RuntimeError("Expected distinct synthetic password hashes after upgrade.")
        if aggregate_hash_digest(h for i,h in enumerate(latest) if i not in legacy) != fixture["currentHashAggregate"]:
            raise RuntimeError("Existing current-password cohort was unexpectedly rewritten.")
        if legacy and aggregate_hash_digest(h for i,h in enumerate(latest) if i in legacy) == fixture["legacyHashAggregate"]:
            raise RuntimeError("Expected exact legacy cohort upgrade.")
        distinct = cursor.execute("""
            SELECT COUNT(DISTINCT u.SecurityStamp) FROM dbo.Users u JOIN dbo.Schools s ON s.Id=u.SchoolId
            WHERE s.SchoolCode=? AND LEFT(u.Username,LEN(?))=?
            """, prefix, prefix + "_s", prefix + "_s").fetchone()[0]
        if distinct != args.students:
            raise RuntimeError("Synthetic session stamps were not unique.")
        def bucket_count(key):
            return int(cursor.execute(
                "SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=?),0)", key
            ).fetchone()[0])
        for user_id, name, _, _, _ in rows:
            if any(bucket_count(key) != 0 for key in bucket_keys(user_id, name)[:2]):
                raise RuntimeError("Successful local proof left an account/pair reservation.")
        expected_network = 0
        if args.mode == "mixed":
            bad = cursor.execute("""
                SELECT Id,CASE WHEN LEFT(PasswordHash,6)='10000.' AND ActiveSessionStamp IS NULL
                    AND ActiveSessionLastActivityAt IS NULL THEN 1 ELSE 0 END
                FROM dbo.Users WHERE Username=?
                """, prefix + "_bad").fetchone()
            if not bad or bad[1] != 1 or cursor.execute("SELECT 1 FROM dbo.Users WHERE Username=?", prefix + "_unknown").fetchone():
                raise RuntimeError("Denied known/unknown login mutated account/session state.")
            for key in bucket_keys(bad[0], prefix + "_bad")[:2] + bucket_keys(0, prefix + "_unknown")[:2]:
                if bucket_count(key) != 8:
                    raise RuntimeError("Expected eight admitted expensive proofs per denied identity pair.")
            expected_network = 16
        after = baseline(cursor)
        if any(after[k] != before[k] for k in ("attempts", "answers", "transfers")) or                 after["sqlSessions"] < before["sqlSessions"] + args.students or after["network"] != expected_network:
            raise RuntimeError("SQL session count, exam/transfer integrity or network count mismatch.")
        if args.mode == "valid" and after["burst"] != 0:
            raise RuntimeError("Successful proofs left short-burst count.")
        # Burst may reset its 30-second generation on a slow mixed run; long
        # count and account/pair buckets remain exact, so report short count
        # separately rather than infer false success or failure from expiry.
        print(json.dumps(dict(result="PASS", students=args.students, mode=args.mode,
                              cohort=args.cohort, protectedSessions=args.students, protectedBrowserIdentityMatches=args.students, uniqueStamps=distinct,
                              legacyUpgrades=len(legacy), currentHashesUnchanged=args.students-len(legacy),
                              deniedProofCount=expected_network, shortBurstCount=after["burst"],
                              sqlSessionDelta=after["sqlSessions"]-before["sqlSessions"],
                              examAttemptAnswerTransferCountDelta=0, latency=latency)))
    finally:
        connection.close()


if __name__ == "__main__":
    cli = arguments(__doc__)
    cli.add_argument("--fixture", required=True)
    cli.add_argument("--summary", required=True)
    try:
        reconcile(cli.parse_args())
    except Exception as error:
        raise SystemExit("Synthetic login reconciliation refused/failed: " + type(error).__name__)
