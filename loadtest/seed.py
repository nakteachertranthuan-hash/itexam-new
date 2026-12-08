"""Populate a marked, isolated SQL Server on this machine. Never target a remote SQL host."""
import argparse
import base64
import hashlib
import json
import os
import re
import secrets


def password_hash(password):
    salt = secrets.token_bytes(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 10000)
    return "10000." + ".".join(base64.b64encode(part).decode("ascii") for part in (salt, key))


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--database", required=True)
    cli.add_argument("--host", default="127.0.0.1")
    cli.add_argument("--port", type=int, default=1433)
    cli.add_argument("--run", required=True, help="Fresh fixture label, 3–12 lowercase ASCII letters/digits")
    cli.add_argument("--students", type=int, default=150)
    cli.add_argument("--template", help="Optional private Google Docs template ID on the separate QA owner")
    args = cli.parse_args()
    if (args.host != "127.0.0.1" or not 1 <= args.port <= 65535
            or args.database.lower() == "nhtuymh5_itexam_new"
            or not re.fullmatch(r"ITExam_LoadTest_[a-zA-Z0-9_]{1,32}", args.database)):
        cli.error("Refusing non-staging database/host. Use loopback and an ITExam_LoadTest_* database.")
    if not re.fullmatch(r"[a-z0-9]{3,12}", args.run) or not 1 <= args.students <= 150:
        cli.error("Use a fresh lowercase run label and 1–150 students.")
    if args.template and not re.fullmatch(r"[a-zA-Z0-9_-]{10,128}", args.template):
        cli.error("Provide a private QA template ID, not a URL.")
    password = os.getenv("LOADTEST_PASSWORD", "")
    if len(password) < 12:
        cli.error("Set LOADTEST_PASSWORD for the fake students (at least 12 characters).")

    import pyodbc

    connection = pyodbc.connect(
        f"DRIVER={{ODBC Driver 18 for SQL Server}};SERVER=tcp:127.0.0.1,{args.port};"
        f"DATABASE={args.database};Trusted_Connection=yes;Encrypt=yes;TrustServerCertificate=yes",
        timeout=5,
    )
    try:
        cursor = connection.cursor()
        effective = cursor.execute(
            "SELECT DB_NAME(), CONVERT(varchar(48), CONNECTIONPROPERTY('local_net_address')), "
            "CONVERT(varchar(32), (SELECT value FROM sys.extended_properties "
            "WHERE class=0 AND name=N'ITExam.LoadTest'))"
        ).fetchone()
        if tuple(effective) != (args.database, "127.0.0.1", "isolated-staging"):
            raise SystemExit("Refusing target: effective database, loopback address or staging marker did not match.")
        fixture = seed(cursor, args, password)
        connection.commit()
        print(json.dumps(fixture))
    finally:
        connection.close()


def seed(db, args, password):
    prefix = "lt_" + args.run
    if db.execute("SELECT 1 FROM dbo.Schools WHERE SchoolCode=?", prefix).fetchone():
        raise SystemExit("Fixture already exists. Choose a new --run; existing fixtures are not modified.")
    subject = db.execute("SELECT Id FROM dbo.Subjects WHERE SubjectCode='TIN' AND IsActive=1").fetchone()
    if subject is None:
        raise SystemExit("Missing TIN subject: initialize the staging schema with current migrations.")
    subject = subject[0]
    now = "GETDATE()"
    school = db.execute(
        f"INSERT dbo.Schools (SchoolCode,SchoolName,IsActive,CreatedAt) OUTPUT INSERTED.Id VALUES (?,?,1,{now})",
        prefix, "LoadTest " + args.run,
    ).fetchone()[0]
    classroom = db.execute(
        f"INSERT dbo.Classes (SchoolId,ClassName,Grade,SchoolYear,IsActive,CreatedAt)"
        f" OUTPUT INSERTED.Id VALUES (?,'6LT',6,?,1,{now})",
        school, db.execute("SELECT CONCAT(YEAR(GETDATE()),'-',YEAR(GETDATE())+1)").fetchone()[0],
    ).fetchone()[0]

    def user(name, role, class_id, subject_id, hash_value):
        return db.execute(
            f"INSERT dbo.Users (Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,SubjectId,"
            f"SecurityStamp,IsActive,GoogleLinkPromptHandled,CreatedAt) OUTPUT INSERTED.Id"
            f" VALUES (?,?,?,?,?,?,?,?,?,1,1,{now})",
            name, hash_value, name, name + "@loadtest.invalid", role, school, class_id, subject_id, secrets.token_hex(16),
        ).fetchone()[0]

    teacher = user(prefix + "_creator", 2, None, subject, None)
    for n in range(1, args.students + 1):
        user(f"{prefix}_s{n:03}", 3, classroom, None, password_hash(password))

    def question(kind, label, options, answer):
        return db.execute(
            f"INSERT dbo.Questions (Grade,QuestionType,Difficulty,ScoringRule,ContentHtml,OptionsJson,"
            f"AnswerKeyJson,IsActive,CreatedByUserId,CreatedAt,SchoolId,SubjectId) OUTPUT INSERTED.Id"
            f" VALUES (6,?,2,1,?,?,?,1,?,{now},?,?)",
            kind, label, json.dumps(options), json.dumps(answer), teacher, school, subject,
        ).fetchone()[0]

    def exam(label, questions):
        exam_id = db.execute(
            f"INSERT dbo.Exams (Grade,Title,DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,"
            f"IsPublished,CreatedByUserId,CreatedAt,SchoolId,SubjectId) OUTPUT INSERTED.Id"
            f" VALUES (6,?,10,1,0,0,1,?,{now},?,?)",
            label, teacher, school, subject,
        ).fetchone()[0]
        for order, question_id in enumerate(questions, 1):
            db.execute("INSERT dbo.ExamQuestions (ExamId,QuestionId,Score,OrderIndex) VALUES (?,?,?,?)",
                       exam_id, question_id, 0.33 if order < 30 else 0.43, order)
        return exam_id

    options = {"options": [{"id": value, "text": "Option " + value} for value in "ABCD"]}
    normal = [question(1, "<p>Load test question " + str(i) + "</p>", options, {"selectedId": "A"})
              for i in range(1, 31)]
    drive = question(7, "<p>Load test Google Docs</p>", {"appType": 1, "templateFileId": args.template}, {"rubric": "QA"})
    topic = db.execute(
        f"INSERT dbo.PracticeTopics (Grade,Title,AppType,TemplateFileId,DefaultDurationMinutes,IsPublished,"
        f"CreatedByUserId,CreatedAt,SchoolId,SubjectId) OUTPUT INSERTED.Id"
        f" VALUES (6,?,1,?,15,1,?,{now},?,?)",
        "LoadTest " + args.run + " Practice", args.template, teacher, school, subject,
    ).fetchone()[0]
    return {"QA_PREFIX": prefix, "STUDENTS": args.students, "examId": exam("LoadTest " + args.run, normal),
            "driveExamId": exam("LoadTest " + args.run + " Drive", normal[:-1] + [drive]), "TOPIC_ID": topic}


if __name__ == "__main__":
    main()
