"""Read-only scoped CI proof; optional one-student pre-recycle ACK/session gate."""
import hashlib,json,os,re,sys,pyodbc
from ci_sql import connection_string, check_ci_sql

def positive(value,maximum):
    if not re.fullmatch(r"[1-9][0-9]{0,18}",value) or int(value)>maximum:
        raise ValueError("Invalid synthetic fixture ID.")
    return int(value)

try:
    args=sys.argv[1:]
    if args and (len(args)!=6 or args[0]!="--recycle1"):
        raise ValueError("Invalid proof request.")
    login=os.environ["ITEXAM_CI_SQL_LOGIN"]
    connection=pyodbc.connect(connection_string("ITExam_LoadTest_CI",15433,proof=True),timeout=5)
    try:
        check_ci_sql(connection)
        cursor=connection.cursor()
        ids=[r[0] for r in cursor.execute("SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration' ORDER BY MigrationId").fetchall()]
        # Exact artifact ID-list bytes are UTF-8 lines; permit only the file newline encodings
        # that produce the single pinned SHA256, never a different ID or order.
        expected="bd7bc2f77733ef72beb395f8dfe90ed8b2986a93132b7d96fcd0cb3af6f67388"
        id_match=(len(ids)==42 and len(set(ids))==42 and any(
            hashlib.sha256((sep.join(ids)+ending).encode("utf-8")).hexdigest()==expected
            for sep in ("\r\n","\n") for ending in ("",sep)))
        if not id_match: raise ValueError("Scoped SQL migration ID pin mismatch.")
        proof={"result":"PASS","login":login,"catalog":"ITExam_LoadTest_CI","host":"127.0.0.1",
               "auth":"SQL","marker":"isolated-staging","nonAdmin":True,"zeroExternalRows":True,
               "migrationCount":len(ids),"migrationIdsMatch":True}
        if args:
            if login!="ITExamLabClient" or args[5] not in ("A","B"):raise ValueError("Invalid pre-recycle proof scope.")
            exam=positive(args[1],2147483647);attempt=positive(args[2],2147483647)
            question=positive(args[3],2147483647);revision=positive(args[4],9223372036854775807)
            counts=cursor.execute("""SELECT
             (SELECT COUNT(*) FROM dbo.Users WHERE Username=N'lt_recycle1_s001' AND IsActive=1
                 AND ActiveSessionStamp=SecurityStamp AND ActiveSessionLastActivityAt IS NOT NULL),
             (SELECT COUNT(*) FROM dbo.ASPStateTempSessions WHERE SessionItemLong IS NOT NULL
                 AND DATALENGTH(SessionItemLong)>0 AND Expires>GETUTCDATE()),
             (SELECT COUNT(*) FROM dbo.ExamAttempts a JOIN dbo.Users u ON u.Id=a.StudentId
                 WHERE u.Username=N'lt_recycle1_s001' AND a.ExamId=? AND a.Id=? AND a.Status=1 AND a.VoidedAt IS NULL),
             (SELECT COUNT(*) FROM dbo.ExamAttempts a JOIN dbo.Users u ON u.Id=a.StudentId
                 WHERE u.Username=N'lt_recycle1_s001' AND a.ExamId=?), 
             (SELECT COUNT(*) FROM dbo.ExamAttemptAnswers WHERE AttemptId=? AND QuestionId=?)""",
             exam,attempt,exam,attempt,question).fetchone()
            if counts[0]!=1 or counts[1]<1 or tuple(counts[2:])!=(1,1,1):
                raise ValueError("Pre-recycle SQL session/attempt/answer counts invalid.")
            answer=cursor.execute("SELECT AnswerRevision,StudentAnswerJson FROM dbo.ExamAttemptAnswers WHERE AttemptId=? AND QuestionId=?",
                                  attempt,question).fetchone()
            if answer is None or answer[0]!=revision or json.loads(answer[1])!={"selectedId":args[5]}:
                raise ValueError("Exact acknowledged answer not verified before recycle.")
            proof.update({"recycle1SessionProof":True,"activeFixtureSession":True,
                          "persistedSessionRows":counts[1],"uniqueDoingAttempt":True,"exactAckInSql":True})
        print(json.dumps(proof))
    finally:
        connection.close()
except Exception:
    raise SystemExit("Disposable SQL proof failed; sensitive details suppressed.") from None
