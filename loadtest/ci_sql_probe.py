import json,os,pyodbc
from ci_sql import connection_string, check_ci_sql
try:
    connection=pyodbc.connect(connection_string("ITExam_LoadTest_CI",15433,proof=True),timeout=5)
    try:
        check_ci_sql(connection)
        print(json.dumps({"result":"PASS","login":os.environ["ITEXAM_CI_SQL_LOGIN"],
                          "catalog":"ITExam_LoadTest_CI","host":"127.0.0.1","auth":"SQL",
                          "marker":"isolated-staging","nonAdmin":True,"zeroExternalRows":True}))
    finally:
        connection.close()
except Exception:
    raise SystemExit("Disposable SQL proof failed; sensitive details suppressed.") from None
