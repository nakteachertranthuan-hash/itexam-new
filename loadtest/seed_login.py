"""Populate only the marked private SQL Express login lab with fake accounts."""
import base64
import hashlib
import json
import os
import secrets
from login_scope import arguments, validate, connect, baseline, legacy_indices, aggregate_hash_digest, synthetic_display_name


def password_hash(password, iterations):
    salt = secrets.token_bytes(16)
    key = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, iterations)
    return str(iterations) + "." + ".".join(base64.b64encode(part).decode("ascii") for part in (salt, key))


def seed(args):
    prefix = validate(args)
    password = os.getenv("LOADTEST_PASSWORD", "")
    if not 12 <= len(password) <= 128:
        raise ValueError("Missing dedicated synthetic login password.")
    # Generate unique salts on synthetic accounts outside the SQL transaction.
    legacy = set(legacy_indices(args.students,args.cohort))
    hashes = [password_hash(password, 10000 if i in legacy else 600000) for i in range(args.students)]
    bad_hash = password_hash(password, 10000) if args.mode == "mixed" else None
    connection = connect(args)
    try:
        cursor = connection.cursor()
        if cursor.execute("SELECT 1 FROM dbo.Schools WHERE SchoolCode=?", prefix).fetchone() or            cursor.execute("SELECT 1 FROM dbo.Users WHERE LEFT(Username,LEN(?))=?", prefix, prefix).fetchone():
            raise RuntimeError("Choose a fresh synthetic fixture.")
        before = baseline(cursor)
        if before["network"] != 0 or before["burst"] != 0:
            raise RuntimeError("Expected clean same-peer rate buckets; valid tiers precede the hostile mixed tier.")
        school = cursor.execute("""
            INSERT dbo.Schools(SchoolCode,SchoolName,IsActive,CreatedAt) OUTPUT INSERTED.Id
            VALUES(?,N'Synthetic login lab',1,GETDATE())
            """, prefix).fetchone()[0]
        school_year = cursor.execute("SELECT CONCAT(YEAR(GETDATE()),'-',YEAR(GETDATE())+1)").fetchone()[0]
        classes = []
        for number in range((args.students + 29) // 30):
            classes.append(cursor.execute("""
                INSERT dbo.Classes(SchoolId,ClassName,Grade,SchoolYear,IsActive,CreatedAt,MaxStudents)
                OUTPUT INSERTED.Id VALUES(?,?,6,?,1,GETDATE(),35)
                """, school, "6LG" + str(number + 1), school_year).fetchone()[0])
        def make_user(name, hash_value, class_id):
            cursor.execute("""
                INSERT dbo.Users(Username,PasswordHash,FullName,Email,Role,SchoolId,ClassId,
                    SecurityStamp,IsActive,GoogleLinkPromptHandled,CreatedAt)
                VALUES(?,?,?,?,3,?,?,?,1,1,GETDATE())
                """, name, hash_value, synthetic_display_name(name), name + "@loadtest.invalid", school, class_id, secrets.token_hex(16))
        for i, hash_value in enumerate(hashes):
            make_user(f"{prefix}_s{i+1:03}", hash_value, classes[i // 30])
        if bad_hash is not None:
            make_user(prefix + "_bad", bad_hash, classes[0])
        connection.commit()
        # Aggregate fixture contract only. No identities, hashes, secrets, SQL IDs.
        print(json.dumps(dict(QA_PREFIX=prefix, STUDENTS=args.students, LOGIN_MODE=args.mode,
                              LOGIN_COHORT=args.cohort,runtimeSha=args.runtime_sha,baseline=before,
                              currentHashAggregate=aggregate_hash_digest(h for i,h in enumerate(hashes) if i not in legacy),
                              legacyHashAggregate=aggregate_hash_digest(h for i,h in enumerate(hashes) if i in legacy),
                              initialLegacyCount=len(legacy))))
    finally:
        connection.close()


if __name__ == "__main__":
    try:
        seed(arguments(__doc__).parse_args())
    except Exception as error:
        raise SystemExit("Synthetic login seed refused/failed: " + type(error).__name__)
