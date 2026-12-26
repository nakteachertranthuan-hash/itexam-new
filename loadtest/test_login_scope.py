import argparse
import base64
import hashlib
import unittest
import tempfile
from pathlib import Path
from login_ci_sql import EXPECTED, MIGRATION_PREFIX, connection_string, reviewed_ids

from login_scope import validate, bucket_keys, aggregate_hash_digest, synthetic_display_name
from seed_login import password_hash
from reconcile_login import check_summary
from teacher_login_spot import teacher_prefix, check_teacher_summary


class LoginLabTest(unittest.TestCase):
    def args(self, **updates):
        return argparse.Namespace(**({**dict(database="ITExam_LoadTest_CI", port=15433,
            runtime_sha="a" * 40, run="fixture30", students=30, mode="valid", cohort="current10k"), **updates}))

    def test_exact_scope(self):
        self.assertEqual(validate(self.args()), "lt_lg_fixture30")
        self.assertEqual(validate(self.args(mode="mixed")), "lt_lg_fixture30")
        for change in (dict(database="nhtuymh5_itexam_new"), dict(database="ITExam_LoadTest_other"),
                       dict(port=1433), dict(runtime_sha="unverified"), dict(run="prod/"),
                       dict(students=31), dict(mode="exam"), dict(mode="mixed", students=150),
                       dict(cohort="unknown"), dict(mode="mixed", cohort="legacy")):
            with self.assertRaises(ValueError):
                validate(self.args(**change))

    def test_separate_teacher_exact_scope_and_single_sample(self):
        self.assertEqual(teacher_prefix(self.args()),"lt_lg_fixture30")
        with self.assertRaises(ValueError): teacher_prefix(self.args(port=1433))
        with self.assertRaises(ValueError): teacher_prefix(self.args(run="prod/"))
        m={"teacher_spot_failure":{"value":0},"teacher_spot_ready_count":{"count":1},"iterations":{"count":1}}
        for n in ("teacher_login_post_wall_ms","teacher_login_post_http_ms","teacher_dashboard_get_http_ms",
                  "teacher_dashboard_ready_wall_ms","teacher_login_flow_wall_ms"): m[n]={"med":123}
        self.assertEqual(check_teacher_summary({"metrics":m})["teacher_dashboard_ready_wall_ms"],123)
        m["teacher_spot_ready_count"]["count"]=2
        with self.assertRaises(RuntimeError): check_teacher_summary({"metrics":m})

    def test_reviewed_sql_auth_no_fallback_or_widening(self):
        env = {**EXPECTED, "ITEXAM_CI_SQL_AUTH":"1", "ITEXAM_CI_SQL_LOGIN":"ITExamLabClient",
               "ITEXAM_CI_SQL_PASSWORD":"Qa!9"+"A"*64,"ITEXAM_G3_RUNTIME_SHA":"a"*40,
               "ITEXAM_G3_IDS_SHA256":"b"*64}
        cs = connection_string("ITExam_LoadTest_CI",15433,env=env)
        self.assertIn("SERVER=tcp:127.0.0.1,15433;",cs)
        self.assertIn("UID=ITExamLabClient;",cs)
        self.assertIn("Trusted_Connection=no;",cs)
        for change in ({"GITHUB_REF":"refs/heads/master"},{"RUNNER_ENVIRONMENT":"self-hosted"},
                       {"GITHUB_EVENT_NAME":"workflow_dispatch"},{"ITEXAM_CI_SQL_AUTH":"0"},
                       {"ITEXAM_CI_SQL_LOGIN":"ITExamLabWeb"},{"ITEXAM_CI_SQL_LOGIN":"sa"},
                       {"ITEXAM_CI_SQL_PASSWORD":"not-ephemeral"},{"ITEXAM_G3_RUNTIME_SHA":"bad"},
                       {"ITEXAM_G3_IDS_SHA256":"bad"}):
            with self.assertRaises(ValueError):
                connection_string("ITExam_LoadTest_CI",15433,env={**env,**change})
        with self.assertRaises(ValueError):
            connection_string("other_db",15433,env=env)

    def test_exact_ordered_reviewed_migration_file(self):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/"itexam-g3-current-login-pinned"/"schema"/"migration-ids.txt"
            path.parent.mkdir(parents=True)
            def write(ids):
                data=("\n".join(ids)+"\n").encode()
                path.write_bytes(data)
                return {"RUNNER_TEMP":temp,"ITEXAM_G3_IDS_FILE":str(path),
                        "ITEXAM_G3_IDS_SHA256":hashlib.sha256(data).hexdigest()}
            env=write(MIGRATION_PREFIX)
            self.assertEqual(reviewed_ids(env),MIGRATION_PREFIX)
            extra=MIGRATION_PREFIX+("202612260900000_SyntheticReviewedAdditionalMigration",)
            self.assertEqual(reviewed_ids(write(extra)),extra)
            with self.assertRaises(ValueError):
                reviewed_ids(env) # exact bytes changed after first pin
            with self.assertRaises(ValueError):
                reviewed_ids(write(tuple(reversed(MIGRATION_PREFIX)))) # wrong order/prefix
            with self.assertRaises(ValueError):
                reviewed_ids(write(MIGRATION_PREFIX[:-1])) # missing G1 migration
            with self.assertRaises(ValueError):
                reviewed_ids({**write(MIGRATION_PREFIX),"ITEXAM_G3_IDS_FILE":str(Path(temp)/"wrong.txt")})

    def test_cohort_hash_aggregate_contains_no_individual_credentials(self):
        self.assertEqual(synthetic_display_name("lt_lg_test30_s001"),"QA login lt_lg_test30_s001")
        with self.assertRaises(ValueError): synthetic_display_name("real_user")
        self.assertEqual(aggregate_hash_digest(["synthetic-a","synthetic-b"]),
                         hashlib.sha256(b"synthetic-a\nsynthetic-b\n").hexdigest())
        self.assertNotEqual(aggregate_hash_digest(["synthetic-a","synthetic-b"]),
                            aggregate_hash_digest(["synthetic-b","synthetic-a"]))

    def test_bucket_digest_and_synthetic_hash_format(self):
        self.assertEqual(bucket_keys(7, "ALIAS"), bucket_keys(7, "other"))
        self.assertEqual(bucket_keys(0, " ALIAS "), bucket_keys(0, "alias"))
        self.assertEqual(len(set(bucket_keys(7, "alias"))), 4)
        self.assertEqual(bucket_keys(0, "")[2], hashlib.sha256(b"network:127.0.0.1").hexdigest().upper())
        password = "synthetic-test-only"
        iterations, salt, key = password_hash(password, 10000).split(".")
        self.assertEqual(iterations, "10000")
        self.assertEqual(base64.b64decode(key), hashlib.pbkdf2_hmac(
            "sha256", password.encode(), base64.b64decode(salt), 10000))

    def summary(self, mode="valid", legacy=True):
        denied = 24 if mode == "mixed" else 0
        counts = dict(login_ready_count=30+denied,valid_login_started=30,valid_login_post_ok=30,
                      valid_login_protected_ok=30,valid_login_identity_ok=30,iterations=30+denied)
        if denied:
            counts.update(denied_login_started=24,denied_login_post_ok=24,denied_login_protected_ok=24)
        result = {name: {"count": count} for name,count in counts.items()}
        result["login_fixture_failure"] = {"value" if legacy else "rate": 0}
        result["valid_login_success"] = {"value" if legacy else "rate": 1}
        if denied:
            result["denied_login_success"] = {"value" if legacy else "rate": 1}
        for name in ("valid_login_post_ms","valid_login_post_http_ms","valid_login_flow_ms","login_protected_get_ms","login_protected_ready_ms",
                     "denied_login_post_ms","denied_login_flow_ms"):
            result[name] = {"med":1,"p(95)":2,"p(99)":3}
        return {"metrics": result if legacy else {k: {"values": v} for k,v in result.items()}}

    def test_summary_legacy_and_nested_exact_counts(self):
        self.assertEqual(check_summary(self.summary(),30,"valid")["valid_login_post_ms"]["p(95)"],2)
        self.assertEqual(check_summary(self.summary("mixed",False),30,"mixed")["denied_login_flow_ms"]["p(99)"],3)
        invalid = self.summary("mixed")
        invalid["metrics"]["denied_login_protected_ok"]["count"] = 23
        with self.assertRaises(ValueError):
            check_summary(invalid,30,"mixed")
        invalid = self.summary()
        invalid["metrics"]["valid_login_identity_ok"]["count"]=29
        with self.assertRaises(ValueError): check_summary(invalid,30,"valid")
        invalid = self.summary()
        invalid["metrics"]["valid_login_success"]["value"] = 0.9
        with self.assertRaises(ValueError):
            check_summary(invalid,30,"valid")


if __name__ == "__main__":
    unittest.main()
