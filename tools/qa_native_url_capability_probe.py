# Dummy native IIS request-target capability probe. Only direct loopback, no credentials.
import http.client
import json
import os
import socket
import sys

PORT = 18444
HOST = "qa-native-capability.invalid"
REF = "refs/heads/lab/qa-native-url-capability-20261226"
CASES = [
    ("canonical", "/Account/Login", [], True),
    ("encoded-lower", "/Account/%4cogin", [], False),
    ("encoded-upper", "/Account/%4Cogin", [], False),
    ("encoded-prefix", "/%41ccount/Login", [], False),
    ("encoded-slash", "/Account%2fLogin", [], False),
    ("encoded-double", "/Account/%254cogin", [], False),
    ("dot", "/Account/./Login", [], False),
    ("parent", "/x/../Account/Login", [], False),
    ("double-slash", "/Account//Login", [], False),
    ("lowercase", "/account/login", [], False),
    ("trailing-slash", "/Account/Login/", [], False),
    ("empty-query", "/Account/Login?", [], False),
    ("query", "/Account/Login?x=1", [], False),
    ("absolute", "http://qa-native-capability.invalid:18444/Account/Login", [], False),
    ("spoof-encoded", "/Account/%4cogin", [("UNENCODED_URL", "/Account/Login"),
        ("UNENCODED-URL", "/Account/Login"), ("X-Original-URL", "/Account/Login"),
        ("X-Rewrite-URL", "/Account/Login")], False),
    ("spoof-canonical", "/Account/Login", [("UNENCODED_URL", "/Account/%4cogin"),
        ("X-Original-URL", "/Account/%4cogin"), ("X-Rewrite-URL", "/Account/%4cogin")], True),
]
FIELDS = {"nativePresent","nativeReadError","nativeMatchesWire","nativeCanonical","rawCanonical",
          "pathCanonical","nativeEqualsManaged","canonicalGate"}

def probe(label, target, headers, should_allow):
    # Exact ASCII request-target, no URL parser, no external host resolution and no redirect.
    wire = ("GET " + target + " HTTP/1.1\r\nHost: " + HOST + ":" + str(PORT) +
            "\r\nConnection: close\r\nX-Capability-Case: " + label + "\r\n")
    wire += "".join(k + ": " + v + "\r\n" for k, v in headers) + "\r\n"
    with socket.create_connection(("127.0.0.1", PORT), timeout=45) as sock:
        sock.settimeout(45)
        sock.sendall(wire.encode("ascii"))
        response = http.client.HTTPResponse(sock, method="GET")
        response.begin()
        status = response.status
        body = response.read(8193)
        if len(body) > 8192:
            return {"case": label, "status": status, "ok": False, "errorType": "BodyBound"}
        content_type = response.getheader("Content-Type", "")
    # Native IIS can reject before the tiny ASP.NET endpoint runs. No raw bodies in evidence.
    if status in {400, 403, 404, 405, 414} and (not should_allow or label == 'spoof-canonical') and "application/json" not in content_type.lower():
        return {"case": label, "status": status, "nativeBlock": True, "ok": True}
    try:
        result = json.loads(body)
        if set(result) != FIELDS or any(type(v) is not bool for v in result.values()):
            raise ValueError()
    except Exception:
        return {"case": label, "status": status, "ok": False, "errorType": "NoDiagnosticBoolean"}
    if should_allow:
        ok = status == 200 and all(result[k] for k in FIELDS-{"nativeReadError"}) and not result["nativeReadError"]
    else:
        # If IIS reached managed code, original target must be available and exactly preserved,
        # and the canonical gate must deny. Normalized-but-denied is insufficient capability.
        ok = (status == 503 and result["nativePresent"] and not result["nativeReadError"]
              and result["nativeMatchesWire"] and not result["canonicalGate"])
    return {"case": label, "status": status, **result, "ok": ok}

def main():
    if (os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted"
            or os.environ.get("GITHUB_REF") != REF):
        print(json.dumps({"case":"scope","ok":False,"errorType":"RunnerGuard"}), flush=True)
        return 1
    failures = 0
    for label, target, extra, allowed in CASES:
        try:
            r = probe(label, target, extra, allowed)
        except Exception as e:
            r = {"case":label,"ok":False,"errorType":type(e).__name__}
        print(json.dumps(r, separators=(",", ":")), flush=True)
        if not r["ok"]:
            failures += 1
            if label == "canonical":
                # Native variable unavailable/unproven; do not proceed with further probes.
                print(json.dumps({"summary":"CAPABILITY_UNAVAILABLE","ok":False}), flush=True)
                return 1
    print(json.dumps({"summary":"PASS" if failures==0 else "CAPABILITY_FAILED","ok":failures==0,
                      "cases":len(CASES),"failures":failures}), flush=True)
    return 0 if failures==0 else 1

if __name__ == "__main__":
    sys.exit(main())
