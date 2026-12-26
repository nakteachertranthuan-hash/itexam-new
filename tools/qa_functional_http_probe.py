# Disposable loopback-only functional QA HTTP probe; no credentials in argv, output or files.
import hashlib
import http.client
import http.cookies
import json
import os
import socket
import ssl
import sys
import urllib.parse
from html.parser import HTMLParser

HOST = "qa-functional-fixture.invalid"
PORT = 443
KEY_HEADER = "X-ITExam-QA-Key"
LOGIN = "/Account/Login"
PROOF = "/Account/QaSessionProof"
LOGOUT = "/Account/Logout"
AUTH = ".ITEXAM_QA_AUTH"
SESSION = "QA_ITEXAM_SESSION"
CSRF = "__RequestVerificationToken_ITEXAM_QA"
CANARY = "/qa-http-canary.txt"

class ProbeFailure(Exception):
    def __init__(self, label, status=None):
        super().__init__(label)
        self.label, self.status = label, status

def need(condition, label, status=None):
    if not condition:
        raise ProbeFailure(label, status)

class Tokens(HTMLParser):
    def __init__(self):
        super().__init__()
        self.values = []
    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "input" and attrs.get("name") == "__RequestVerificationToken":
            self.values.append(attrs.get("value"))

class DirectTLS(http.client.HTTPSConnection):
    def __init__(self, context, expected):
        super().__init__(HOST, PORT, timeout=65, context=context)
        self.expected = expected
    def connect(self):
        raw = socket.create_connection(("127.0.0.1", PORT), timeout=65)
        try:
            self.sock = self._context.wrap_socket(raw, server_hostname=HOST)
            need(self.sock.getpeername()[0] == "127.0.0.1", "not-loopback")
            need(hashlib.sha256(self.sock.getpeercert(binary_form=True)).hexdigest() == self.expected,
                 "tls-pin-mismatch")
        except Exception:
            raw.close()
            raise

class Probe:
    def __init__(self, config):
        need(os.environ.get("GITHUB_ACTIONS") == "true" and
             os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted" and
             os.environ.get("GITHUB_REF") == "refs/heads/lab/functional-qa-http-precisely-20261226",
             "runner-scope")
        need(set(config) == {"key", "username", "password", "pem", "certsha"}, "input-shape")
        need(len(config["key"]) == 43 and config["username"].startswith("qa_auth_"), "fixture-shape")
        self.cfg = config
        self.ctx = ssl.create_default_context(cafile=config["pem"])
        self.ctx.check_hostname = True
        self.ctx.verify_mode = ssl.CERT_REQUIRED
        self.jar = {}
        self.flags = {}
        self.csrf = None
        self.old = None
        self.count = 0
    def req(self, label, method, path, expected, *, keys=None, host=HOST,
            cookies=None, body=None, content_type=None, extra=(), remember=False, app_headers=False, reject_no_cookie=False):
        need(path.startswith("/") and not path.startswith("//"), "path-scope")
        conn = DirectTLS(self.ctx, self.cfg["certsha"])
        try:
            conn.putrequest(method, path, skip_host=True, skip_accept_encoding=True)
            conn.putheader("Host", host)
            conn.putheader("Connection", "close")
            if keys is None:
                keys = [self.cfg["key"]]
            for key in keys:
                conn.putheader(KEY_HEADER, key)
            for name, value in extra:
                conn.putheader(name, value)
            if cookies:
                conn.putheader("Cookie", "; ".join(k + "=" + v for k, v in cookies.items()))
            if body is not None:
                conn.putheader("Content-Type", content_type or "application/x-www-form-urlencoded")
                conn.putheader("Content-Length", str(len(body)))
            conn.endheaders(body)
            response = conn.getresponse()
            status = response.status
            # Never print response headers, content, tokens or redirect location.
            headers = response.getheaders()
            text = response.read(131073)
            need(len(text) <= 131072, label + "-body-bound", status)
            need(status in expected, label, status)
            h = {k.lower(): v for k, v in headers}
            if app_headers:
                need("no-store" in h.get("cache-control", "").lower() and
                     "noindex" in h.get("x-robots-tag", "").lower() and
                     h.get("x-content-type-options", "").lower() == "nosniff" and
                     "default-src 'none'" in h.get("content-security-policy", ""),
                     label + "-security-headers", status)
            if reject_no_cookie:
                need("location" not in h and not any(k.lower() == "set-cookie" for k, _ in headers),
                     label + "-redirect-or-cookie", status)
            if remember:
                for name, value in headers:
                    if name.lower() == "set-cookie":
                        parsed = http.cookies.SimpleCookie()
                        parsed.load(value)
                        for k, morsel in parsed.items():
                            if k in {AUTH, SESSION, CSRF}:
                                if not morsel.value or morsel.get("max-age") == "0":
                                    self.jar.pop(k, None)
                                    self.flags.pop(k, None)
                                else:
                                    self.jar[k] = morsel.coded_value
                                    self.flags[k] = bool(morsel["secure"] and morsel["httponly"])
            self.count += 1
            return status, text, h
        finally:
            conn.close()
    def raw_target(self, label, target, keys, extra=()):
        # Byte-exact request target. DirectTLS verifies same loopback/SNI/cert pin.
        # All targets and headers are fixed synthetic test vectors supplied by command().
        allowed_targets = {"/Account/%4cogin", "/Account/%4Cogin", "/%41ccount/Login",
            "/Account%2fLogin", "/Account/%254cogin", "/Account/./Login",
            "/x/../Account/Login", "/Account//Login", "/account/login",
            "/Account/Login/", "/Account/Login?", "/Account/Login?x=1",
            "https://qa-functional-fixture.invalid:443/Account/Login", "/Account/Login"}
        need(target in allowed_targets, "raw-target-scope")
        conn = DirectTLS(self.ctx, self.cfg["certsha"])
        try:
            conn.connect()
            line = "GET " + target + " HTTP/1.1\r\nHost: " + HOST + "\r\nConnection: close\r\n"
            line += "".join(KEY_HEADER + ": " + key + "\r\n" for key in keys)
            line += "".join(name + ": " + value + "\r\n" for name, value in extra)
            conn.sock.sendall((line + "\r\n").encode("ascii"))
            response = http.client.HTTPResponse(conn.sock, method="GET")
            response.begin()
            status = response.status
            # Never print raw wire, response bodies, headers or credential values.
            body = response.read(131073)
            need(len(body) <= 131072, label + "-body-bound", status)
            need(status in {400, 403, 404, 405, 414, 503}, label, status)
            if status == 503:
                h = {k.lower(): v for k, v in response.getheaders()}
                need("no-store" in h.get("cache-control", "").lower() and
                     "noindex" in h.get("x-robots-tag", "").lower() and
                     h.get("x-content-type-options", "").lower() == "nosniff" and
                     "default-src 'none'" in h.get("content-security-policy", ""),
                     label + "-security-headers", status)
            self.count += 1
        finally:
            conn.close()
    def hidden(self, body):
        p = Tokens()
        p.feed(body.decode("utf-8", errors="replace"))
        need(len(p.values) == 1 and p.values[0], "csrf-hidden-field")
        return p.values[0]
    def form(self, username=None, password=None, token=None):
        return urllib.parse.urlencode({
            "__RequestVerificationToken": self.csrf if token is None else token,
            "UsernameOrEmail": username or self.cfg["username"],
            "Password": password or self.cfg["password"],
            "ReturnUrl": PROOF,
        }).encode()
    def command(self, stage):
        n = self.count
        if stage == "negative":
            self.req("no-key", "GET", LOGIN, {503}, keys=[], app_headers=True)
            self.req("wrong-key", "GET", LOGIN, {503}, keys=["A" * 43], app_headers=True)
            self.req("duplicate-key", "GET", LOGIN, {400, 503}, keys=[self.cfg["key"]] * 2)
            self.req("authorization", "GET", LOGIN, {400, 503}, extra=[("Authorization", "Basic ZHVtbXk=")])
            self.req("proxy-authorization", "GET", LOGIN, {400, 503}, extra=[("Proxy-Authorization", "Basic ZHVtbXk=")])
            self.req("wrong-host", "GET", LOGIN, {400, 404, 503}, host="wrong-fixture.invalid")
            self.req("host-port", "GET", LOGIN, {400, 404, 503}, host=HOST + ":443")
            self.req("query", "GET", LOGIN + "?x=1", {503}, app_headers=True)
            self.req("lowercase", "GET", "/account/login", {503}, app_headers=True)
            self.req("encoded", "GET", "/Account/%4cogin", {400, 404, 503})
            self.req("head", "HEAD", LOGIN, {503}, app_headers=True)
            self.req("other-route", "GET", "/Exam", {503}, app_headers=True)
            self.req("root", "GET", "/", {503}, app_headers=True)
            self.req("get-logout", "GET", LOGOUT, {503}, app_headers=True)
            self.req("post-proof", "POST", PROOF, {503}, body=b"x=1", app_headers=True)
            self.req("method-override", "POST", LOGIN, {503}, body=b"x=1", extra=[("X-HTTP-Method-Override", "GET")])
            self.req("bad-content-type", "POST", LOGIN, {503}, body=b"x=1", content_type="text/plain")
            self.req("bad-charset", "POST", LOGIN, {503}, body=b"x=1", content_type="application/x-www-form-urlencoded;charset=latin1")
            self.req("duplicate-field", "POST", LOGIN, {503}, body=b"UsernameOrEmail=a&UsernameOrEmail=b")
            for _ in range(2):
                self.req("canary-no-key", "GET", CANARY, {403, 404, 503}, keys=[])
                self.req("canary-with-key", "GET", CANARY, {403, 404, 503})
            self.req("private-manifest", "GET", "/App_Data/ITExamConfig/qa-functional-target.xml", {403, 404, 503})
            self.req("private-bin", "GET", "/bin/itexam-v2.dll", {403, 404, 503})
        elif stage == "native-targets":
            targets = [
                ("encoded-lower", "/Account/%4cogin"), ("encoded-upper", "/Account/%4Cogin"),
                ("encoded-prefix", "/%41ccount/Login"), ("encoded-slash", "/Account%2fLogin"),
                ("double-escape", "/Account/%254cogin"), ("dot", "/Account/./Login"),
                ("parent", "/x/../Account/Login"), ("double-slash", "/Account//Login"),
                ("lowercase", "/account/login"), ("trailing", "/Account/Login/"),
                ("empty-query", "/Account/Login?"), ("query", "/Account/Login?x=1"),
                ("absolute", "https://qa-functional-fixture.invalid:443/Account/Login")]
            for label, target in targets:
                self.raw_target("raw-" + label + "-valid-key", target, [self.cfg["key"]])
                self.raw_target("raw-" + label + "-no-key", target, [])
            self.raw_target("raw-encoded-wrong-key", "/Account/%4cogin", ["A" * 43])
            spoof = [("UNENCODED_URL", LOGIN), ("UNENCODED-URL", LOGIN),
                     ("X-Original-URL", LOGIN), ("X-Rewrite-URL", LOGIN)]
            self.raw_target("raw-spoof-encoded-valid-key", "/Account/%4cogin", [self.cfg["key"]], spoof)
            self.raw_target("raw-spoof-encoded-no-key", "/Account/%4cogin", [], spoof)
            self.raw_target("raw-spoof-canonical-no-key", LOGIN, [], spoof)
        elif stage == "login-page":
            _, body, _ = self.req("login-page", "GET", LOGIN, {200}, remember=True, app_headers=True)
            need(b"ITExam QA synthetic local authentication" in body, "expected-login-view")
            self.csrf = self.hidden(body)
            need(CSRF in self.jar and self.flags.get(CSRF), "secure-csrf-cookie")
        elif stage == "login-missing-csrf":
            self.req(stage, "POST", LOGIN, {503}, cookies=self.jar, body=b"UsernameOrEmail=x&Password=y&ReturnUrl=z",
                     app_headers=True, reject_no_cookie=True)
        elif stage == "login-wrong-csrf":
            self.req(stage, "POST", LOGIN, {400}, cookies=self.jar, body=self.form(token="invalid"),
                     app_headers=True, reject_no_cookie=True)
        elif stage == "login-wrong-csrf-cookie":
            self.req(stage, "POST", LOGIN, {400}, cookies={CSRF: "invalid"}, body=self.form(),
                     app_headers=True, reject_no_cookie=True)
        elif stage == "wrong-user":
            self.req(stage, "POST", LOGIN, {503}, cookies=self.jar, body=self.form(username="not_the_fixture"))
        elif stage == "wrong-password":
            self.req(stage, "POST", LOGIN, {401}, cookies=self.jar, body=self.form(password="invalid-fixture-password"))
        elif stage == "signin":
            _, _, h = self.req("valid-login", "POST", LOGIN, {302}, cookies=self.jar, body=self.form(), remember=True, app_headers=True)
            need(h.get("location") == PROOF, "exact-proof-redirect")
            need(AUTH in self.jar and SESSION in self.jar and self.flags.get(AUTH) and self.flags.get(SESSION),
                 "dedicated-secure-auth-session-cookies")
            _, body, _ = self.req("proof", "GET", PROOF, {200}, cookies=self.jar, remember=True, app_headers=True)
            need(b"ITExam QA authenticated synthetic session." in body, "expected-proof-view")
            self.csrf = self.hidden(body)
            self.old = dict(self.jar)
        elif stage == "presession-deny":
            self.req("proof-no-key", "GET", PROOF, {503}, keys=[], cookies=self.jar, app_headers=True)
            self.req("session-cookie-alone", "GET", PROOF, {401}, cookies={SESSION: self.jar[SESSION]}, app_headers=True)
            self.req("proof-query", "GET", PROOF + "?x=1", {503}, cookies=self.jar, app_headers=True)
            self.req("warm-static-no-key", "GET", CANARY, {403, 404, 503}, keys=[], cookies=self.jar)
        elif stage == "auth-only":
            self.req("forms-cookie-alone", "GET", PROOF, {401}, cookies={AUTH: self.jar[AUTH]}, app_headers=True)
        elif stage == "logout-wrong-csrf":
            body = urllib.parse.urlencode({"__RequestVerificationToken": "invalid"}).encode()
            self.req(stage, "POST", LOGOUT, {400}, cookies=self.jar, body=body,
                     app_headers=True, reject_no_cookie=True)
        elif stage == "logout-wrong-csrf-cookie":
            body = urllib.parse.urlencode({"__RequestVerificationToken": self.csrf}).encode()
            self.req(stage, "POST", LOGOUT, {400}, cookies={**self.jar, CSRF: "invalid"}, body=body,
                     app_headers=True, reject_no_cookie=True)
        elif stage == "logout-token-without-forms":
            body = urllib.parse.urlencode({"__RequestVerificationToken": self.csrf}).encode()
            self.req(stage, "POST", LOGOUT, {401}, cookies={SESSION: self.jar[SESSION], CSRF: self.jar[CSRF]},
                     body=body, app_headers=True, reject_no_cookie=True)
        elif stage == "logout-token-without-session":
            body = urllib.parse.urlencode({"__RequestVerificationToken": self.csrf}).encode()
            self.req(stage, "POST", LOGOUT, {401}, cookies={AUTH: self.jar[AUTH], CSRF: self.jar[CSRF]},
                     body=body, app_headers=True)
        elif stage == "logout":
            body = urllib.parse.urlencode({"__RequestVerificationToken": self.csrf}).encode()
            _, _, h = self.req("valid-logout", "POST", LOGOUT, {302}, cookies=self.jar, body=body, remember=True, app_headers=True)
            need(h.get("location") == LOGIN, "exact-login-redirect")
            self.req("old-session-after-logout", "GET", PROOF, {401}, cookies=self.old, app_headers=True)
        elif stage in {"wrong-marker", "expired-marker"}:
            self.req(stage, "GET", LOGIN, {503}, app_headers=True)
        else:
            raise ProbeFailure("unknown-stage")
        return self.count - n

def main():
    stage = "initialize"
    try:
        cfg = json.loads(sys.stdin.buffer.readline().decode('utf-8-sig'))
        probe = Probe(cfg)
        print(json.dumps({"stage": stage, "ok": True, "count": 0}), flush=True)
        for raw in sys.stdin.buffer:
            stage = json.loads(raw.decode('utf-8-sig'))["stage"]
            if stage == "stop":
                print(json.dumps({"stage": stage, "ok": True, "count": 0}), flush=True)
                break
            n = probe.command(stage)
            print(json.dumps({"stage": stage, "ok": True, "count": n}), flush=True)
    except ProbeFailure as e:
        print(json.dumps({"stage": stage, "ok": False, "case": e.label, "status": e.status}), flush=True)
        sys.exit(1)
    except Exception as e:
        # Never report exception messages/traceback; they may contain request internals.
        print(json.dumps({"stage": stage, "ok": False, "errorType": type(e).__name__}), flush=True)
        sys.exit(1)

if __name__ == "__main__":
    main()
