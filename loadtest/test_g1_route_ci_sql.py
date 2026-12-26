import hashlib
import pathlib
import tempfile
import unittest
from g1_route_ci_sql import *

class ScopeTests(unittest.TestCase):
    def env(self):
        return {**EXPECTED, "ITEXAM_CI_SQL_AUTH":"1", "ITEXAM_CI_SQL_LOGIN":"ITExamLabClient",
          "ITEXAM_CI_SQL_PASSWORD":"Qa!9"+"A"*64, "ITEXAM_G1_RUNTIME_SHA":"a"*40, "ITEXAM_G1_IDS_SHA256":"b"*64}
    def test_exact_private_sql_auth(self):
        value=connection_string(CATALOG,PORT,env=self.env())
        self.assertIn("SERVER=tcp:127.0.0.1,15433",value)
        self.assertIn("Trusted_Connection=no",value)
        for key,value in {"GITHUB_REF":"refs/heads/master","RUNNER_ENVIRONMENT":"self-hosted",
                          "ITEXAM_CI_SQL_AUTH":"0","ITEXAM_CI_SQL_PASSWORD":"real",
                          "ITEXAM_G1_RUNTIME_SHA":"oops","ITEXAM_CI_SQL_LOGIN":"sa"}.items():
            with self.assertRaises(ValueError): connection_string(CATALOG,PORT,env={**self.env(),key:value})
        for database,port,drive in [("other",PORT,False),(CATALOG,1433,False),(CATALOG,PORT,True)]:
            with self.assertRaises(ValueError): connection_string(database,port,drive=drive,env=self.env())
        with self.assertRaises(ValueError): connection_string(CATALOG,PORT,env={**self.env(),"ITEXAM_CI_SQL_LOGIN":"ITExamLabWeb"})
        self.assertIn("UID=ITExamLabWeb",connection_string(CATALOG,PORT,proof=True,env={**self.env(),"ITEXAM_CI_SQL_LOGIN":"ITExamLabWeb"}))
    def test_exact_ordered_migration_pins(self):
        self.assertEqual(validate_ids(MIGRATION_PREFIX),MIGRATION_PREFIX)
        later=MIGRATION_PREFIX+("202612260900000_FixtureLater",)
        self.assertEqual(validate_ids(later),later)
        for bad in [MIGRATION_PREFIX[:-1],tuple(reversed(MIGRATION_PREFIX)),MIGRATION_PREFIX+MIGRATION_PREFIX[-1:],MIGRATION_PREFIX[:20]+("202611270000000_Unexpected",)+MIGRATION_PREFIX[21:]]:
            with self.assertRaises(ValueError): validate_ids(bad)
    def test_file_hash_and_scope(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=pathlib.Path(tmp)/"itexam-g1-route-pinned"/"schema"/"migration-ids.txt"
            path.parent.mkdir(parents=True)
            path.write_text("\n".join(MIGRATION_PREFIX)+"\n",encoding="utf-8")
            env={**self.env(),"RUNNER_TEMP":tmp,"ITEXAM_G1_IDS_FILE":str(path),"ITEXAM_G1_IDS_SHA256":hashlib.sha256(path.read_bytes()).hexdigest()}
            self.assertEqual(reviewed_ids(env),MIGRATION_PREFIX)
            with self.assertRaises(ValueError): reviewed_ids({**env,"ITEXAM_G1_IDS_FILE":str(path.parent/"other.txt")})
            path.write_text("tampered",encoding="utf-8")
            with self.assertRaises(ValueError): reviewed_ids(env)

if __name__ == "__main__": unittest.main()
