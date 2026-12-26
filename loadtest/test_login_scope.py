import argparse
import base64
import hashlib
import unittest

from login_scope import validate, bucket_keys
from seed_login import password_hash
from reconcile_login import check_summary


class LoginLabTest(unittest.TestCase):
    def args(self, **updates):
        return argparse.Namespace(**({**dict(database="ITExam_LoadTest_CI", port=15433,
            runtime_sha="a" * 40, run="fixture30", students=30, mode="valid"), **updates}))

    def test_exact_scope(self):
        self.assertEqual(validate(self.args()), "lt_lg_fixture30")
        self.assertEqual(validate(self.args(mode="mixed")), "lt_lg_fixture30")
        for change in (dict(database="nhtuymh5_itexam_new"), dict(database="ITExam_LoadTest_other"),
                       dict(port=1433), dict(runtime_sha="unverified"), dict(run="prod/"),
                       dict(students=31), dict(mode="exam"), dict(mode="mixed", students=150)):
            with self.assertRaises(ValueError):
                validate(self.args(**change))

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
                      valid_login_protected_ok=30,iterations=30+denied)
        if denied:
            counts.update(denied_login_started=24,denied_login_post_ok=24,denied_login_protected_ok=24)
        result = {name: {"count": count} for name,count in counts.items()}
        result["login_fixture_failure"] = {"value" if legacy else "rate": 0}
        result["valid_login_success"] = {"value" if legacy else "rate": 1}
        if denied:
            result["denied_login_success"] = {"value" if legacy else "rate": 1}
        for name in ("valid_login_post_ms","valid_login_flow_ms","login_protected_get_ms",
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
        invalid["metrics"]["valid_login_success"]["value"] = 0.9
        with self.assertRaises(ValueError):
            check_summary(invalid,30,"valid")


if __name__ == "__main__":
    unittest.main()
