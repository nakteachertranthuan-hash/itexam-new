"""Read-only reconciliation of k6 synthetic exam ACKs against a marked staging SQL DB.

No writes or production access. Run on the isolated SQL staging host after the test ends.
"""
import argparse
import json
import re


def require(condition, message):
    if not condition:
        raise ValueError(message)


def positive_id(value):
    require(isinstance(value, str) and re.fullmatch(r"[1-9]\d{0,9}", value)
            and int(value) <= 2147483647, "Invalid fixture ID in evidence.")
    return int(value)


def parse_evidence(lines, prefix, exam_id, students):
    require(re.fullmatch(r"lt_[a-z0-9]{3,12}", prefix) and 1 <= students <= 150, "Invalid fixture scope.")
    names = {f"{prefix}_s{n:03}" for n in range(1, students + 1)}
    last = {}
    receipts = {}
    attempt_by_name = {}
    ack_count = 0
    for line in lines:
        line = line.strip()
        if not line:
            continue
        if line.startswith("ITEXAM_ACK "):
            kind, data = "ack", line[len("ITEXAM_ACK "):]
        elif line.startswith("ITEXAM_RECEIPT "):
            kind, data = "receipt", line[len("ITEXAM_RECEIPT "):]
        else:
            raise ValueError("Unexpected console evidence; use a fresh k6 --log-format=raw --console-output file.")
        record = json.loads(data)
        require(isinstance(record, dict) and record.get("prefix") == prefix
                and record.get("examId") == exam_id and record.get("username") in names,
                "Evidence belongs to a different fixture.")
        name, attempt = record["username"], positive_id(record.get("attemptId"))
        require(attempt_by_name.setdefault(name, attempt) == attempt, "Multiple attempts in evidence.")
        require(name not in receipts, "Evidence repeated or ACK logged after receipt.")
        if kind == "receipt":
            receipts[name] = attempt
            continue
        question = positive_id(record.get("questionId"))
        version = record.get("revision")
        require(isinstance(version, str) and re.fullmatch(r"[1-9]\d{0,18}", version)
                and int(version) <= 9223372036854775807, "Invalid ACK revision.")
        selected = record.get("selectedId")
        require(selected in ("A", "B"), "Invalid synthetic answer.")
        key = (name, question)
        expected = last.get(key, (0, None))[0] + 1
        require(int(version) == expected, "Missing or repeated ACK revision in evidence.")
        last[key] = (int(version), selected)
        ack_count += 1
    require(set(receipts) == names, "Missing submit receipt for one or more fixture students.")
    require({name for name, _ in last} == names, "Missing autosave evidence for one or more fixture students.")
    require(len(set(receipts.values())) == students, "Different students have the same attempt ID.")
    return last, receipts, ack_count


def reconcile_rows(last, receipts, attempt_rows, answer_rows, expected_questions):
    seen = set()
    for username, attempt_id, status, submit_time, voided_at in attempt_rows:
        require(username in receipts and username not in seen, "Unexpected student or duplicate exam attempt.")
        seen.add(username)
        require(attempt_id == receipts[username] and status == 2 and submit_time is not None
                and voided_at is None, "Fixture attempt not manually submitted or receipt ID mismatches SQL.")
    require(seen == set(receipts), "Missing fixture attempt.")

    answers = set()
    row_counts = {name: 0 for name in receipts}
    observed_ack = set()
    for username, attempt_id, question_id, revision, raw_json in answer_rows:
        key = (username, question_id)
        require(username in receipts and receipts[username] == attempt_id and key not in answers
                and question_id in expected_questions, "Unexpected or duplicate single-choice answer row.")
        answers.add(key)
        row_counts[username] += 1
        if key not in last:
            require(revision == 0 and raw_json is None, "SQL answer/revision without matching ACK evidence.")
            continue
        expected_revision, selected = last[key]
        require(revision == expected_revision, "Acknowledged revision does not match SQL.")
        try:
            stored = json.loads(raw_json)
        except (ValueError, TypeError):
            raise ValueError("Acknowledged answer missing or invalid in SQL.") from None
        require(stored == {"selectedId": selected}, "Acknowledged answer payload differs in SQL.")
        observed_ack.add(key)
    require(observed_ack == set(last), "An acknowledged answer row is missing from SQL.")
    require(all(count == len(expected_questions) for count in row_counts.values()), "Missing fixture question row.")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--database", required=True)
    cli.add_argument("--host", default="127.0.0.1")
    cli.add_argument("--port", type=int, default=1433)
    cli.add_argument("--prefix", required=True)
    cli.add_argument("--exam-id", type=int, required=True)
    cli.add_argument("--students", type=int, required=True)
    cli.add_argument("--mode", choices=["exam", "exam-drive"], default="exam")
    cli.add_argument("--evidence", required=True)
    args = cli.parse_args()
    if (args.host != "127.0.0.1" or not 1 <= args.port <= 65535
            or not re.fullmatch(r"ITExam_LoadTest_[a-zA-Z0-9_]{1,32}", args.database)
            or not re.fullmatch(r"lt_[a-z0-9]{3,12}", args.prefix)
            or not 1 <= args.students <= 150 or not 1 <= args.exam_id <= 2147483647):
        cli.error("Refusing non-staging SQL target or invalid fixture scope.")
    with open(args.evidence, encoding="utf-8-sig") as evidence:
        last, receipts, ack_count = parse_evidence(evidence, args.prefix, args.exam_id, args.students)

    import pyodbc
    from g1_route_ci_sql import connection_string, check_ci_sql

    connection = pyodbc.connect(connection_string(args.database, args.port, drive=args.mode != 'exam'), timeout=5)
    try:
        check_ci_sql(connection, allow_drawio=True)
        cursor = connection.cursor()
        effective = cursor.execute(
            "SELECT DB_NAME(), CONVERT(varchar(48), CONNECTIONPROPERTY('local_net_address')), "
            "CONVERT(varchar(32), (SELECT value FROM sys.extended_properties "
            "WHERE class=0 AND name=N'ITExam.LoadTest'))"
        ).fetchone()
        require(tuple(effective) == (args.database, "127.0.0.1", "isolated-staging"),
                "Refusing target: effective database, loopback address or staging marker did not match.")
        expected_title = "LoadTest " + args.prefix[3:] + (" Drive" if args.mode == "exam-drive" else "")
        scope = cursor.execute(
            "SELECT e.Title FROM dbo.Exams e JOIN dbo.Schools s ON s.Id=e.SchoolId "
            "WHERE e.Id=? AND s.SchoolCode=?", args.exam_id, args.prefix,
        ).fetchone()
        require(scope is not None and scope[0] == expected_title, "Exam does not match the requested synthetic fixture.")
        question_rows = cursor.execute(
            "SELECT eq.QuestionId FROM dbo.ExamQuestions eq JOIN dbo.Exams e ON e.Id=eq.ExamId "
            "JOIN dbo.Schools s ON s.Id=e.SchoolId JOIN dbo.Questions q ON q.Id=eq.QuestionId "
            "WHERE eq.ExamId=? AND s.SchoolCode=? AND q.QuestionType=1", args.exam_id, args.prefix,
        ).fetchall()
        expected_questions = {row[0] for row in question_rows}
        require(len(question_rows) == len(expected_questions) == (29 if args.mode == "exam-drive" else 30),
                "Exam single-choice question IDs do not match the expected seed size.")
        attempts = cursor.execute(
            "SELECT u.Username, a.Id, a.Status, a.SubmitTime, a.VoidedAtUtc "
            "FROM dbo.Users u JOIN dbo.Schools s ON s.Id=u.SchoolId "
            "LEFT JOIN dbo.ExamAttempts a ON a.StudentId=u.Id AND a.ExamId=? "
            "WHERE s.SchoolCode=? AND u.Role=3", args.exam_id, args.prefix,
        ).fetchall()
        answers = cursor.execute(
            "SELECT u.Username,t.Id,a.QuestionId,a.AnswerRevision,a.StudentAnswerJson "
            "FROM dbo.ExamAttemptAnswers a JOIN dbo.ExamAttempts t ON t.Id=a.AttemptId "
            "JOIN dbo.Users u ON u.Id=t.StudentId JOIN dbo.Schools s ON s.Id=u.SchoolId "
            "JOIN dbo.Exams e ON e.Id=t.ExamId AND e.SchoolId=s.Id "
            "JOIN dbo.Questions q ON q.Id=a.QuestionId "
            "WHERE t.ExamId=? AND s.SchoolCode=? AND u.Role=3 AND q.QuestionType=1",
            args.exam_id, args.prefix,
        ).fetchall()
        reconcile_rows(last, receipts, attempts, answers, expected_questions)
    finally:
        connection.close()
    print(json.dumps({"result": "PASS", "fixture": args.prefix, "students": args.students,
                      "acknowledgements": ack_count, "latest_answers_verified": len(last),
                      "duplicate_attempts": 0, "mismatched_acknowledged_answers": 0}))


if __name__ == "__main__":
    try:
        main()
    except Exception:
        raise SystemExit("G1_ROUTE_RECONCILIATION_FAILED") from None
