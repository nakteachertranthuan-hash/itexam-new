"""Read-only scoped SQL identities and migration/permissions proof for exact route lab."""
import json
import sys
from g1_route_ci_sql import connection_string, check_ci_sql, test_applock, CATALOG, PORT
def main():
    import pyodbc
    conn = pyodbc.connect(connection_string(CATALOG, PORT, proof=True), timeout=5, autocommit=True)
    try:
        result = check_ci_sql(conn)
        test_applock(conn)
        result["appLock"] = True
        print(json.dumps(result))
    finally:
        conn.close()
if __name__ == "__main__":
    try: main()
    except Exception:
        print("G1_ROUTE_SQL_PROOF_FAILED", file=sys.stderr)
        raise SystemExit(1)
