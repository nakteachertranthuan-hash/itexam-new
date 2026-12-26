# Credential-free startup preflight; no sockets, no web requests or real secrets.
import json
import os
import ssl
import sys

REF = "refs/heads/lab/functional-qa-preflight-20261226"
class Guard(Exception):
    pass

def need(ok, case):
    if not ok:
        raise Guard(case)

def main():
    mode = sys.argv[1] if len(sys.argv) == 2 else "invalid"
    stage = "initialize"
    bom = None
    try:
        need(mode in {"original", "inspect", "fixed"}, "mode")
        need(os.environ.get("GITHUB_ACTIONS") == "true" and
             os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted" and
             os.environ.get("GITHUB_REF") == REF, "runner-scope")
        if mode == "original":
            # Exact original stream/text decoding.
            cfg = json.loads(sys.stdin.readline())
        else:
            raw = sys.stdin.buffer.readline()
            bom = raw.startswith(b"\xef\xbb\xbf")
            text = raw.decode("utf-8-sig" if mode == "fixed" else (sys.stdin.encoding or "utf-8"))
            cfg = json.loads(text)
        need(set(cfg) == {"key", "username", "password", "pem", "certsha"}, "input-shape")
        # Literal public dummy strings, never actual cryptographic key/password.
        need(cfg["key"] == "A" * 43 and cfg["username"] == "qa_auth_" + "a" * 32
             and cfg["password"] == "dummy-fixture-not-secret", "fixture-shape")
        need(len(cfg["certsha"]) == 64, "cert-shape")
        ctx = ssl.create_default_context(cafile=cfg["pem"])
        ctx.check_hostname = True
        ctx.verify_mode = ssl.CERT_REQUIRED
        # No TLS connection or I/O except read public PEM and stdin.
        print(json.dumps({"stage": stage, "ok": True, "case": "ok", "bom": bom}), flush=True)
    except Guard as e:
        print(json.dumps({"stage": stage, "ok": False, "case": str(e), "bom": bom}), flush=True)
        sys.exit(1)
    except Exception as e:
        print(json.dumps({"stage": stage, "ok": False, "errorType": type(e).__name__, "bom": bom}), flush=True)
        sys.exit(1)

if __name__ == "__main__":
    main()
