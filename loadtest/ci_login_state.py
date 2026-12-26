"""Disposable one-fixture login evidence, read-only counts; no values or session payloads."""
import json,pyodbc
from ci_sql import connection_string, check_ci_sql
try:
    c=pyodbc.connect(connection_string("ITExam_LoadTest_CI",15433),timeout=5)
    try:
        check_ci_sql(c)
        r=c.cursor().execute("""SELECT
          (SELECT COUNT(*) FROM dbo.Users WHERE Username=N'lt_diag1_s001' AND IsActive=1),
          (SELECT COUNT(*) FROM dbo.Users WHERE Username=N'lt_diag1_s001' AND IsActive=1
            AND ActiveSessionStamp=SecurityStamp AND ActiveSessionLastActivityAt IS NOT NULL),
          (SELECT COUNT(*) FROM dbo.ASPStateTempSessions WHERE SessionItemLong IS NOT NULL AND DATALENGTH(SessionItemLong)>0),
          (SELECT COUNT(*) FROM dbo.ExamAttempts)""").fetchone()
        if r[0]!=1 or r[1] not in (0,1) or r[2]<0 or r[3]!=0:
            raise ValueError("Invalid scoped counts.")
        print(json.dumps({"result":"PASS","fixtureUsers":r[0],"activeSessions":r[1],
                          "persistedSessions":r[2],"otherAttempts":r[3]}))
    finally:
        c.close()
except Exception:
    raise SystemExit("Scoped login state failed; details suppressed.") from None
