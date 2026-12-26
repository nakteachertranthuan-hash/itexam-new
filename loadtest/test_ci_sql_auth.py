import unittest
from ci_sql import connection_string
class GuardTests(unittest.TestCase):
    def test_default(self):
        self.assertIn("Trusted_Connection=yes", connection_string("ITExam_LoadTest_A",1433,env={}))
    def test_explicit(self):
        env={"ITEXAM_CI_SQL_AUTH":"1","GITHUB_ACTIONS":"true","RUNNER_ENVIRONMENT":"github-hosted",
            "RUNNER_OS":"Windows","GITHUB_REPOSITORY":"nakteachertranthuan-hash/itexam-new",
            "GITHUB_REF":"refs/heads/lab/itexam-ci-load-probe-verified","GITHUB_EVENT_NAME":"push",
            "ITEXAM_CI_SQL_LOGIN":"ITExamLabClient","ITEXAM_CI_SQL_PASSWORD":"Qa!9"+"A"*64}
        self.assertIn("Trusted_Connection=no",connection_string("ITExam_LoadTest_CI",15433,env=env))
        for key in env:
            bad=dict(env);bad[key]="bad"
            with self.assertRaises(ValueError):connection_string("ITExam_LoadTest_CI",15433,env=bad)
        for db,port,drive in [("ITExam_LoadTest_Else",15433,False),("ITExam_LoadTest_CI",1433,False),("ITExam_LoadTest_CI",15433,True)]:
            with self.assertRaises(ValueError):connection_string(db,port,drive=drive,env=env)
        bad=dict(env,ITEXAM_CI_SQL_LOGIN="ITExamLabWeb")
        with self.assertRaises(ValueError):connection_string("ITExam_LoadTest_CI",15433,env=bad)
        self.assertIn("UID=ITExamLabWeb",connection_string("ITExam_LoadTest_CI",15433,proof=True,env=bad))
if __name__ == "__main__": unittest.main()
