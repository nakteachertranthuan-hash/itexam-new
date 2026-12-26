"""One fresh synthetic G1 route fixture; exact guarded scoped loopback SQL only."""
import argparse
import base64
import hashlib
import json
import os
import re
import secrets
import sys
from g1_route_ci_sql import CATALOG, PORT, connection_string, check_ci_sql

def password_hash(password):
    salt = secrets.token_bytes(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 10000)
    return "10000." + ".".join(base64.b64encode(part).decode("ascii") for part in (salt, key))

def seed(db, label, password):
    prefix = "lt_" + label
    if db.execute("SELECT 1 FROM dbo.Schools WHERE SchoolCode=?", prefix).fetchone():
        raise ValueError("Fresh fixture is required.")
    subject = db.execute("SELECT Id FROM dbo.Subjects WHERE SubjectCode='TIN' AND IsActive=1").fetchone()
    if subject is None:
        raise ValueError("Missing exact schema subject.")
    subject = subject[0]
    year = db.execute("SELECT CONCAT(YEAR(GETDATE()),'-',YEAR(GETDATE())+1)").fetchone()[0]
    school = db.execute("""INSERT dbo.Schools(SchoolCode,SchoolName,IsActive,CreatedAt)
        OUTPUT INSERTED.Id VALUES(?,?,1,GETDATE())""", prefix, "LoadTest "+label).fetchone()[0]
    classroom = db.execute("""INSERT dbo.Classes(SchoolId,ClassName,Grade,SchoolYear,IsActive,CreatedAt)
        OUTPUT INSERTED.Id VALUES(?,'6LT',6,?,1,GETDATE())""", school, year).fetchone()[0]
    def user(name, role, class_id, subject_id, hash_value):
        return db.execute("""INSERT dbo.Users(Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,SubjectId,
         SecurityStamp,IsActive,GoogleLinkPromptHandled,CreatedAt)
         OUTPUT INSERTED.Id VALUES(?,?,?,?,?,?,?,?,?,1,1,GETDATE())""",
         name,hash_value,name,name+"@loadtest.invalid",role,school,class_id,subject_id,secrets.token_hex(16)).fetchone()[0]
    teacher = user(prefix+"_creator",2,None,subject,password_hash(password))
    student = user(prefix+"_s001",3,classroom,None,password_hash(password))
    db.execute("""INSERT dbo.TeacherClassAssignments(TeacherId,ClassId,SubjectId,SchoolYear,IsActive,AssignedAt)
        VALUES(?,?,?,?,1,GETDATE())""",teacher,classroom,subject,year)
    options = json.dumps({"options":[{"id":x,"text":"Option "+x} for x in "ABCD"]})
    key = json.dumps({"selectedId":"A"})
    questions = []
    for i in range(1,31):
        q = db.execute("""INSERT dbo.Questions(Grade,QuestionType,Difficulty,ScoringRule,ContentHtml,OptionsJson,
          AnswerKeyJson,IsActive,CreatedByUserId,CreatedAt,SchoolId,SubjectId)
          OUTPUT INSERTED.Id VALUES(6,1,2,1,?,?,?,1,?,GETDATE(),?,?)""",
          "<p>Load test question "+str(i)+"</p>",options,key,teacher,school,subject).fetchone()[0]
        questions.append(q)
    exam = db.execute("""INSERT dbo.Exams(Grade,Title,DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,
        IsPublished,CreatedByUserId,CreatedAt,SchoolId,SubjectId)
        OUTPUT INSERTED.Id VALUES(6,?,10,1,0,0,1,?,GETDATE(),?,?)""","LoadTest "+label,teacher,school,subject).fetchone()[0]
    for i,q in enumerate(questions,1):
        db.execute("INSERT dbo.ExamQuestions(ExamId,QuestionId,Score,OrderIndex) VALUES(?,?,?,?)",exam,q,0.33 if i<30 else 0.43,i)
    # Draw.io topic uses no Drive key or remote service. Negative route probe must not create a practice.
    topic = db.execute("""INSERT dbo.PracticeTopics(Grade,Title,AppType,DefaultDurationMinutes,IsPublished,
        CreatedByUserId,CreatedAt,SchoolId,SubjectId)
        OUTPUT INSERTED.Id VALUES(6,?,4,15,1,?,GETDATE(),?,?)""","LoadTest "+label+" Drawing",teacher,school,subject).fetchone()[0]
    lesson = db.execute("""INSERT dbo.Lessons(Grade,Title,ContentHtml,ContentType,OrderIndex,IsPublished,IsLocked,
        CreatedByUserId,CreatedAt,SchoolId,SubjectId,QuizPassScore)
        OUTPUT INSERTED.Id VALUES(6,?,N'<p>Isolated route fixture</p>',0,1,1,0,?,GETDATE(),?, ?,6.5)""",
        "LoadTest "+label+" Lesson",teacher,school,subject).fetchone()[0]
    return {"QA_PREFIX":prefix,"STUDENTS":1,"examId":exam,"topicId":topic,"lessonId":lesson}

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--run",required=True)
    args=parser.parse_args()
    if not re.fullmatch(r"[a-z0-9]{3,12}",args.run): raise ValueError("Invalid fixture label.")
    password=os.environ.get("LOADTEST_PASSWORD","")
    if len(password)<12: raise ValueError("Synthetic credential missing.")
    import pyodbc
    conn=pyodbc.connect(connection_string(CATALOG,PORT),timeout=5)
    try:
        check_ci_sql(conn)
        result=seed(conn.cursor(),args.run,password)
        conn.commit()
        print(json.dumps(result))
    finally: conn.close()
if __name__=="__main__":
    try: main()
    except Exception:
        print("G1_ROUTE_SEED_FAILED",file=sys.stderr)
        raise SystemExit(1)
