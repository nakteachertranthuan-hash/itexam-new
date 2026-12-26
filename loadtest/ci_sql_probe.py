"""Read-only scoped CI proof; optional one-student pre-recycle ACK/session gate."""
import hashlib,json,os,re,sys,pyodbc
from ci_sql import connection_string, check_ci_sql

class GateFailure(Exception):
    def __init__(self, code):
        self.code=code

def require(ok, code):
    if not ok: raise GateFailure(code)

def positive(value,maximum):
    require(bool(re.fullmatch(r"[1-9][0-9]{0,18}",value)) and int(value)<=maximum,"INVALID_ARGS")
    return int(value)

# Exact read-only metadata coverage for scoped SQL proof, pre-recycle counts and reconcile.py.
# Application columns come from pinned 0-to-42 SQL, session columns from the verified 1.1 provider schema.
REQUIRED={
 "Users":("Id","Username","Role","SchoolId","IsActive","SecurityStamp","ActiveSessionStamp","ActiveSessionLastActivityAt"),
 "Schools":("Id","SchoolCode"),
 "Exams":("Id","Title","SchoolId"),
 "Questions":("Id","QuestionType"),
 "ExamQuestions":("ExamId","QuestionId"),
 "ExamAttempts":("Id","ExamId","StudentId","Status","SubmitTime","VoidedAtUtc"),
 "ExamAttemptAnswers":("Id","AttemptId","QuestionId","AnswerRevision","StudentAnswerJson"),
 "__MigrationHistory":("MigrationId","ContextKey"),
 "ASPStateTempSessions":("SessionId","Expires","SessionItemLong"),
 "PracticeDriveJobs":(),"ExamPracticeCaptureJobs":(),"PracticeDriveFolders":(),
 "ExamPracticeArtifacts":(),"StudentPractices":()
}
def validate_metadata(cursor):
    # Fixed table names, no caller-controlled SQL identifiers; the scoped reader can inspect its own catalog.
    rows=cursor.execute("""SELECT TABLE_NAME,COLUMN_NAME,DATA_TYPE,CHARACTER_MAXIMUM_LENGTH,COLLATION_NAME,IS_NULLABLE
      FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=N'dbo' AND TABLE_NAME IN
      (N'Users',N'Schools',N'Exams',N'Questions',N'ExamQuestions',N'ExamAttempts',N'ExamAttemptAnswers',
       N'__MigrationHistory',N'ASPStateTempSessions',N'PracticeDriveJobs',N'ExamPracticeCaptureJobs',
       N'PracticeDriveFolders',N'ExamPracticeArtifacts',N'StudentPractices')""").fetchall()
    meta={}
    for row in rows:
        meta.setdefault(row[0],{})[row[1]]=(row[2],row[3],row[4],row[5])
    require(all(table in meta and all(column in meta[table] for column in cols)
                for table,cols in REQUIRED.items()),"SCHEMA_COLUMNS")
    ints={"Users":("Id","Role","SchoolId"),"Schools":("Id",),"Exams":("Id","SchoolId"),"Questions":("Id","QuestionType"),
          "ExamQuestions":("ExamId","QuestionId"),"ExamAttempts":("Id","ExamId","StudentId","Status"),
          "ExamAttemptAnswers":("Id","AttemptId","QuestionId")}
    require(all(meta[table][column][0]=="int" for table,cols in ints.items() for column in cols),"SCHEMA_TYPES")
    require(meta["Users"]["IsActive"][0]=="bit"
            and meta["Users"]["Username"][:2]==("nvarchar",100)
            and meta["Users"]["ActiveSessionLastActivityAt"][0]=="datetime"
            and meta["ExamAttempts"]["VoidedAtUtc"][0]=="datetime"
            and meta["ExamAttempts"]["SubmitTime"][0]=="datetime"
            and meta["ExamAttemptAnswers"]["AnswerRevision"][0]=="bigint"
            and meta["ExamAttemptAnswers"]["AnswerRevision"][3]=="NO"
            and meta["ExamAttemptAnswers"]["StudentAnswerJson"][:2]==("nvarchar",-1)
            and meta["ASPStateTempSessions"]["SessionId"][:2]==("nvarchar",88)
            and meta["ASPStateTempSessions"]["Expires"][0]=="datetime"
            and meta["ASPStateTempSessions"]["SessionItemLong"][0]=="image","SCHEMA_TYPES")
    stamp=meta["Users"]["SecurityStamp"];active=meta["Users"]["ActiveSessionStamp"]
    require(stamp[:2]==("varchar",64) and active[:2]==("varchar",64)
            and bool(stamp[2]) and stamp[2]==active[2],"STAMP_COLLATION")

def safe_sql_codes(error):
    # Never emit exception messages, query, parameters or connection string.
    state=error.args[0] if error.args and isinstance(error.args[0],str) else ""
    state=state if re.fullmatch(r"[A-Z0-9]{5}",state) else "UNKNOWN"
    candidates=[]
    for part in error.args[1:]:
        if isinstance(part,str):
            candidates.extend(re.findall(r"\((-?[0-9]{1,10})\)(?=\s*(?:\([A-Za-z][A-Za-z0-9_]*\)|$))",part))
    number="UNKNOWN"
    if candidates and -2147483648<=int(candidates[-1])<=2147483647:
        number=str(int(candidates[-1]))
    return state,number

def report_failure(code,phase,state="UNKNOWN",number="UNKNOWN"):
    # All values are allowlisted literals or validated SQLSTATE/SQL error Number.
    print("CI_GATE_FAIL code="+code+" phase="+phase+" sqlstate="+state+" sqlnumber="+number,file=sys.stderr)

phase="args"
try:
    args=sys.argv[1:]
    require(not args or (len(args)==6 and args[0]=="--recycle1"),"INVALID_ARGS")
    phase="scope"
    login=os.environ["ITEXAM_CI_SQL_LOGIN"]
    try:
        conn_string=connection_string("ITExam_LoadTest_CI",15433,proof=True)
    except ValueError:
        raise GateFailure("SQL_SCOPE") from None
    connection=pyodbc.connect(conn_string,timeout=5)
    try:
        try:
            check_ci_sql(connection)
        except ValueError:
            raise GateFailure("SQL_SCOPE") from None
        cursor=connection.cursor()
        phase="schema_metadata"
        validate_metadata(cursor)
        phase="migration_ids"
        ids=[r[0] for r in cursor.execute("SELECT MigrationId FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration' ORDER BY MigrationId").fetchall()]
        expected="bd7bc2f77733ef72beb395f8dfe90ed8b2986a93132b7d96fcd0cb3af6f67388"
        id_match=(len(ids)==42 and len(set(ids))==42 and any(
            hashlib.sha256((sep.join(ids)+ending).encode("utf-8")).hexdigest()==expected
            for sep in ("\r\n","\n") for ending in ("",sep)))
        require(id_match,"MIGRATION_IDS")
        proof={"result":"PASS","login":login,"catalog":"ITExam_LoadTest_CI","host":"127.0.0.1",
               "auth":"SQL","marker":"isolated-staging","nonAdmin":True,"zeroExternalRows":True,
               "migrationCount":len(ids),"migrationIdsMatch":True,"schemaColumnsMatch":True,"stampCollationMatch":True}
        if args:
            phase="args"
            require(login=="ITExamLabClient" and args[5] in ("A","B"),"INVALID_ARGS")
            exam=positive(args[1],2147483647);attempt=positive(args[2],2147483647)
            question=positive(args[3],2147483647);revision=positive(args[4],9223372036854775807)
            phase="recycle_counts"
            counts=cursor.execute("""SELECT
             (SELECT COUNT(*) FROM dbo.Users WHERE Username=N'lt_recycle1_s001' AND IsActive=1
                 AND ActiveSessionStamp=SecurityStamp AND ActiveSessionLastActivityAt IS NOT NULL),
             (SELECT COUNT(*) FROM dbo.ASPStateTempSessions WHERE SessionItemLong IS NOT NULL
                 AND DATALENGTH(SessionItemLong)>0 AND Expires>GETUTCDATE()),
             (SELECT COUNT(*) FROM dbo.ExamAttempts a JOIN dbo.Users u ON u.Id=a.StudentId
                 WHERE u.Username=N'lt_recycle1_s001' AND a.ExamId=? AND a.Id=? AND a.Status=1 AND a.VoidedAtUtc IS NULL),
             (SELECT COUNT(*) FROM dbo.ExamAttempts a JOIN dbo.Users u ON u.Id=a.StudentId WHERE u.Username=N'lt_recycle1_s001' AND a.ExamId=?),
             (SELECT COUNT(*) FROM dbo.ExamAttemptAnswers WHERE AttemptId=? AND QuestionId=?)""",
             exam,attempt,exam,attempt,question).fetchone()
            require(counts is not None and len(counts)==5,"SQL_RESULT_SHAPE")
            require(counts[0]==1,"ACTIVE_SESSION")
            require(counts[1]>=1,"PERSISTED_SESSION")
            require(counts[2]==1,"DOING_ATTEMPT")
            require(counts[3]==1,"ATTEMPT_COUNT")
            require(counts[4]==1,"ANSWER_COUNT")
            phase="ack_answer"
            answer=cursor.execute("SELECT AnswerRevision,StudentAnswerJson FROM dbo.ExamAttemptAnswers WHERE AttemptId=? AND QuestionId=?",
                                  attempt,question).fetchone()
            require(answer is not None and answer[0]==revision,"ACK_REVISION")
            try:
                payload=json.loads(answer[1])
            except (ValueError,TypeError):
                raise GateFailure("ACK_PAYLOAD") from None
            require(payload=={"selectedId":args[5]},"ACK_PAYLOAD")
            proof.update({"recycle1SessionProof":True,"activeFixtureSession":True,
                          "persistedSessionRows":counts[1],"uniqueDoingAttempt":True,"exactAckInSql":True})
        print(json.dumps(proof))
    finally:
        connection.close()
except GateFailure as e:
    report_failure(e.code,phase);sys.exit(1)
except pyodbc.Error as e:
    state,number=safe_sql_codes(e)
    report_failure("SQL_ERROR",phase,state,number);sys.exit(1)
except Exception:
    report_failure("UNEXPECTED",phase);sys.exit(1)
