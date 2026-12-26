"""Scoped one-teacher seed/reconcile for dormant current10k HTTP spot check."""
import argparse
import json
import os
import re
import secrets
from pathlib import Path
from login_scope import CATALOG, PORT, connect_exact_runtime, baseline, bucket_keys, aggregate_hash_digest
from seed_login import password_hash
from reconcile_login import metric

def args_parser():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("action",choices=("seed","reconcile"))
    p.add_argument("--database",required=True)
    p.add_argument("--port",required=True,type=int)
    p.add_argument("--runtime-sha",required=True)
    p.add_argument("--run",required=True)
    p.add_argument("--fixture")
    p.add_argument("--summary")
    return p

def teacher_prefix(args):
    if args.database!=CATALOG or args.port!=PORT or not re.fullmatch(r"[0-9a-f]{40}",args.runtime_sha) or not re.fullmatch(r"[a-z0-9]{3,12}",args.run):
        raise ValueError("Refusing non-private teacher spot scope.")
    return "lt_lg_"+args.run

def seed(args):
    prefix=teacher_prefix(args);username=prefix+"_t"
    if args.fixture or args.summary:
        raise ValueError("Teacher seed does not accept result paths.")
    password=os.getenv("LOADTEST_PASSWORD","")
    if not 12<=len(password)<=128: raise ValueError("Missing synthetic teacher password.")
    hashed=password_hash(password,10000)
    cn=connect_exact_runtime(args)
    try:
        c=cn.cursor()
        if c.execute("SELECT 1 FROM dbo.Users WHERE Username=? OR LEFT(Username,LEN(?))=?",username,prefix,prefix).fetchone() or c.execute(
                "SELECT 1 FROM dbo.Schools WHERE SchoolCode=?",prefix).fetchone() or c.execute("SELECT 1 FROM dbo.Subjects WHERE SubjectCode=?",prefix).fetchone():
            raise RuntimeError("Fresh synthetic teacher fixture required.")
        before=baseline(c)
        if before["network"]!=0 or before["burst"]!=0: raise RuntimeError("Run teacher spot before hostile student tier.")
        school=c.execute("INSERT dbo.Schools(SchoolCode,SchoolName,IsActive,CreatedAt) OUTPUT INSERTED.Id VALUES(?,?,1,GETDATE())",
                         prefix,"Synthetic teacher school").fetchone()[0]
        year=c.execute("SELECT CONCAT(YEAR(GETDATE()),'-',YEAR(GETDATE())+1)").fetchone()[0]
        classes=[]
        for code in ("QA-T-","QA-X-"):
            classes.append(c.execute("INSERT dbo.Classes(SchoolId,ClassName,Grade,SchoolYear,IsActive,CreatedAt,MaxStudents) OUTPUT INSERTED.Id VALUES(?,?,6,?,1,GETDATE(),35)",
                                     school,code+prefix,year).fetchone()[0])
        subject=c.execute("INSERT dbo.Subjects(SubjectCode,SubjectName,IsActive,CreatedAt) OUTPUT INSERTED.Id VALUES(?,?,1,GETDATE())",
                          prefix,"Synthetic teacher subject").fetchone()[0]
        teacher=c.execute("""INSERT dbo.Users(Username,PasswordHash,FullName,Email,Role,SchoolId,SubjectId,
            SecurityStamp,IsActive,GoogleLinkPromptHandled,CreatedAt) OUTPUT INSERTED.Id VALUES(?,?,?,?,2,?,?,?,1,1,GETDATE())""",
            username,hashed,"QA teacher "+username,username+"@loadtest.invalid",school,subject,secrets.token_hex(16)).fetchone()[0]
        c.execute("INSERT dbo.TeacherClassAssignments(TeacherId,ClassId,SubjectId,SchoolYear,IsActive,AssignedAt) VALUES(?,?,?,?,1,GETDATE())",
                  teacher,classes[0],subject,year)
        cn.commit()
        print(json.dumps(dict(QA_PREFIX=prefix,LOGIN_MODE="teacher-spot",LOGIN_COHORT="current10k",STUDENTS=1,
                              runtimeSha=args.runtime_sha,baseline=before,hashAggregate=aggregate_hash_digest([hashed]))))
    finally: cn.close()

def check_teacher_summary(summary):
    if metric(summary,"teacher_spot_failure","rate")!=0 or metric(summary,"teacher_spot_ready_count","count")!=1 or metric(summary,"iterations","count")!=1:
        raise RuntimeError("Teacher spot claims failed.")
    # Exactly one sample: do not pretend it is a population p95.
    return {n:metric(summary,n,"med") for n in ("teacher_login_post_wall_ms","teacher_login_post_http_ms",
        "teacher_dashboard_get_http_ms","teacher_dashboard_ready_wall_ms","teacher_login_flow_wall_ms")}

def reconcile(args):
    prefix=teacher_prefix(args);username=prefix+"_t"
    if not args.fixture or not args.summary: raise ValueError("Exact fixture and summary required.")
    f=json.loads(Path(args.fixture).read_text(encoding="utf-8-sig"))
    if (f.get("QA_PREFIX"),f.get("LOGIN_MODE"),f.get("LOGIN_COHORT"),f.get("STUDENTS"),f.get("runtimeSha")) != (
            prefix,"teacher-spot","current10k",1,args.runtime_sha) or not re.fullmatch(r"[0-9a-f]{64}",f.get("hashAggregate","")):
        raise RuntimeError("Teacher fixture provenance mismatch.")
    before=f["baseline"]
    if set(before)!={"attempts","answers","transfers","sqlSessions","network","burst"} or before["network"]!=0 or before["burst"]!=0:
        raise RuntimeError("Teacher fixture baseline invalid.")
    latency=check_teacher_summary(json.loads(Path(args.summary).read_text(encoding="utf-8-sig")))
    cn=connect_exact_runtime(args)
    try:
        c=cn.cursor()
        rows=c.execute("""SELECT u.Id,u.PasswordHash,u.FullName,CASE WHEN u.Role=2 AND u.IsActive=1
            AND u.ClassId IS NULL AND u.SubjectId=sb.Id AND u.ActiveSessionStamp=u.SecurityStamp
            AND u.ActiveSessionLastActivityAt IS NOT NULL THEN 1 ELSE 0 END
            FROM dbo.Users u JOIN dbo.Schools s ON s.Id=u.SchoolId
            JOIN dbo.Subjects sb ON sb.SubjectCode=? WHERE u.Username=? AND s.SchoolCode=?""",prefix,username,prefix).fetchall()
        if len(rows)!=1 or rows[0][2]!="QA teacher "+username or rows[0][3]!=1 or not rows[0][1].startswith("10000.") or aggregate_hash_digest([rows[0][1]])!=f["hashAggregate"]:
            raise RuntimeError("Teacher exact session/role/school/subject/hash mismatch.")
        id=rows[0][0]
        assignments=c.execute("""SELECT cl.ClassName FROM dbo.TeacherClassAssignments a
            JOIN dbo.Classes cl ON cl.Id=a.ClassId JOIN dbo.Users u ON u.Id=a.TeacherId
            JOIN dbo.Schools s ON s.Id=cl.SchoolId WHERE a.TeacherId=? AND s.SchoolCode=?
            AND a.SubjectId=u.SubjectId AND a.SchoolYear=cl.SchoolYear AND a.IsActive=1 AND cl.IsActive=1""",id,prefix).fetchall()
        if [r[0] for r in assignments]!=["QA-T-"+prefix] or c.execute("SELECT COUNT_BIG(*) FROM dbo.TeacherClassAssignments WHERE TeacherId=?",id).fetchval()!=1:
            raise RuntimeError("Teacher assigned scope mismatch.")
        if c.execute("SELECT COUNT_BIG(*) FROM dbo.Classes cl JOIN dbo.Schools s ON s.Id=cl.SchoolId WHERE s.SchoolCode=?",prefix).fetchval()!=2:
            raise RuntimeError("Expected distinct assigned and decoy class.")
        for key in bucket_keys(id,username):
            if c.execute("SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=?),0)",key).fetchval()!=0:
                raise RuntimeError("Teacher current proof left a bucket charge.")
        after=baseline(c)
        if any(after[k]!=before[k] for k in ("attempts","answers","transfers","network","burst")) or after["sqlSessions"]<before["sqlSessions"]+1:
            raise RuntimeError("Teacher protected SQL session/exam integrity mismatch.")
        print(json.dumps(dict(result="PASS",syntheticTeachers=1,protectedTeacherIdentityMatches=1,assignedClasses=1,
                              unassignedDecoyExcluded=True,currentHashesUnchanged=1,automaticRehashes=0,
                              teacherDashboardServerReady=True,latencySingleSampleMs=latency)))
    finally: cn.close()

if __name__=="__main__":
    try:
        a=args_parser().parse_args()
        (seed if a.action=="seed" else reconcile)(a)
    except Exception as e:
        raise SystemExit("Teacher login spot refused/failed: "+type(e).__name__)
