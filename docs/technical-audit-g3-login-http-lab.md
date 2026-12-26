# Standalone synthetic HTTP login workload — pluggable lab contract

This suite is benchmark tooling only. It must run inside the independently
reviewed ephemeral GitHub-hosted full IIS / local SQL Express harness on
exact branch `refactor/technical-audit-g3-login-lab`, with an explicit
approved lock for the exact combined G1+CNG runtime source, ordered static
43-migration schema (44+ only for separately approved integrated sources)
and verified materialized runtime. No deployment package
or live Plesk/site/production access. Do not invoke against an unpinned runtime.

## Harness prerequisites

- Exact reserved HTTPS alias `https://itexam-load.staging.example:18443`,
  hosts/binding to IPv4 loopback, valid trusted lab certificate. Verify firewall
  isolation of external interfaces for owned IIS, SQL and client executables;
  no real credentials, Drive/email/OAuth, proxies or cloud load exports.
- Local SQL Express `tcp:127.0.0.1,15433`, catalog `ITExam_LoadTest_CI`,
  metadata markers `ITExam.LoadTest=isolated-staging` and
  `ITExam.RuntimeSourceSha=<exact 40-character lowercase source SHA>`.
  Exact ordered migration history including the full reviewed historical
  42-ID prefix and `202612260815000_AddLocalLoginThrottle`; SQL-backed
  ASP.NET session, compat130, zero Drive/workspace rows. Use separate scoped
  **SQL-authentication** client/web logins (Windows SAM/NTLM had failed on
  hosted lab runners; deliberately no integrated-auth fallback).
- The adapted guard `loadtest/login_ci_sql.py` derives from reviewed G1
  guard at 3124fec567d71fed509985735071d2cd119fc152. It requires GitHub-hosted
  Windows exact repo/ref/push environment, `ITEXAM_CI_SQL_AUTH=1`,
  `ITEXAM_CI_SQL_LOGIN=ITExamLabClient`, ephemeral generated
  `ITEXAM_CI_SQL_PASSWORD` in the harness process environment and exact
  password format. Never accept the web login in seed/reconcile or print
  a connection string. SQL independently verifies original/effective
  login/database user, SQL auth, loopback, source/fixture markers,
  reader/writer, no sysadmin/db_owner/db_ddladmin/msdb/CONTROL SERVER,
  exact Express instance/schema and zero external rows.
- Lock-pinned ordered migration ID bytes must be at
  `RUNNER_TEMP/itexam-g3-login-pinned/schema/migration-ids.txt`. The reviewed
  harness passes `ITEXAM_G3_RUNTIME_SHA`, `ITEXAM_G3_IDS_FILE` and
  `ITEXAM_G3_IDS_SHA256`; helper checks exact runtime SHA against command
  argument and DB marker, exact file path/bytes SHA, unique sorted 43-ID
  historical prefix plus explicitly reviewed additional IDs and exact live
  migration history. No arbitrary count-only acceptance.
- Dedicated synthetic `LOADTEST_PASSWORD` (12–128 chars) supplied through
  the process environment, not command line/log.
- Build and test exact runtime in its isolated workflow; no actual target
  Windows trust/CNG availability is established by this lab. Keep native
  writer HOLD until separately verified on approved target QA and rollback
  review. This suite measures full MVC endpoint behavior, not just CNG.

## Workload phase

Use fresh private database/owned site for login workload. Valid tiers **30,
100, 150** first, then mixed tier **30 valid + 12 known wrong + 12 unknown**.
Each tier creates fresh fixture labels. Do not continue after lower tier
failure. Retain only aggregate synthetic evidence and reconcile while owned
site/SQL are still available. Do not replay a failed tier against used users.

Copy `login_ci_sql.py`, `login_scope.py`, `seed_login.py`, `reconcile_login.py`
into the client tools directory under the reviewed harness with only scoped
SQL-auth environment and exact GitHub-hosted/manifest guards. For each tier invoke
`seed_login.py` using guarded parameters:

```text
--database ITExam_LoadTest_CI --port 15433 --runtime-sha <exact SHA>
--run <fresh lowercase alphanumeric 3–12 chars> --students <30|100|150>
--mode <valid|mixed>
```

Capture stdout as the fixture JSON (aggregate prefix/counts/runtime SHA/baseline
only). Seeds use unique random salts, 50% legacy 10k and 50% current 600k
PBKDF2-HMAC-SHA256, separate fake school/classes, no actual student identity.

Set k6 environment:
```text
TARGET_URL=https://itexam-load.staging.example:18443
STAGING_HOSTS=itexam-load.staging.example
QA_PREFIX=<fixture QA_PREFIX>
STUDENTS=<fixture STUDENTS>
LOGIN_MODE=<fixture LOGIN_MODE>
LOGIN_WINDOW_SECONDS=30
K6_NO_USAGE_REPORT=true
K6_INSECURE_SKIP_TLS_VERIFY=false
```
Run pinned k6 on `loadtest/login.js` with `--summary-export` to private report
directory and `--summary-trend-stats=avg,min,med,max,p(90),p(95),p(99)`.
No per-user logs, HTTP debug/body dumps, cloud metrics or secret arguments.

Every VU fetches the actual MVC login form and anti-forgery token, reaches one
common barrier, submits POST /Account/Login without automatic redirects.
Valid login must redirect locally to /Exam, then same cookie jar GET /Exam
must render status 200 with a valid logout CSRF form. Denied known/unknown/
throttled attempt must render the identical generic denial and be redirected
to login by the protected route. We do not logout before private SQL
reconciliation; final owned lab shutdown/cleanup removes synthetic sessions.
Measure login POST, end-to-end valid/denied and protected GET p50/p95/p99,
exact success/denied counters, no invented production latency SLA.

Run `reconcile_login.py` under the same restricted SQL-auth client, with the same
seed parameters and `--fixture <fixture JSON> --summary <k6 summary JSON>`.
It checks exact expected metric counts/Rate values, uniquely admitted active
stamps and 600k upgrades for all synthetic valid accounts, protected route
proof and SQL session row increase, no successful leftover account/pair
reservations; hostile mixed tier must preserve denied account/session state,
consume exactly eight pair attempts per known/unknown identity and sixteen
long network reservations. The short burst generation count is reported
separately since a long run may cross its 30-second reset. The previous
exam/answer/login-transfer row counts remain unchanged. No raw usernames,
IDs, stamps, password hashes or credentials are printed.

Offline tests: `node loadtest/test_login_staging.mjs`,
`node --input-type=module --check < loadtest/login.js`,
`python -B loadtest/test_login_scope.py` (includes exact SQL-auth branch/credential/file/hash/ordered IDs guards,
pinned k6 legacy `Rate.value` summary format and newer nested format). These do not execute
IIS or SQL. Actual HTTP evidence remains pending approved harness pins.

Cohort distinction follow-up (offline tools only; not activation): require
explicit `--cohort alternating|current|legacy` on seed/reconcile and exact
`LOGIN_COHORT` in k6 env. Mixed hostile workload is only alternating
30-student cohort; valid workloads may be all-current or all-legacy
30/100/150. Fresh current-password fixtures represent returning-user
password cost without an existing active device session; no hidden repeated
login against active real sessions. Generate each synthetic salt outside
SQL and retain only an ordered aggregate SHA256 of synthetic password hash
strings per initial cohort, never print individual password/stamp/hash/ID.
After real POST/local redirect and protected Exam GET with same Forms+SQL
session, scoped SQL reconciliation verifies exact synthetic identities,
all current hashes/stamps distinct, original current cohort aggregate
unchanged, legacy cohort changed to current factor, all expected counts
and zero exam/answer/transfer changes. Report aggregate upgrade and
unchanged count plus p50/p95/p99 POST/protected-flow latency, distinct from
exam submit SLA. Offline Python guard/vector/summary tests six PASS, Node
guard plus k6 module syntax PASS. No runtime lock/config/hosting activation.

Preactivation isolation hardening (tool-only, no run): guard rejects any
nonempty HTTP_PROXY/HTTPS_PROXY/ALL_PROXY case-insensitively, and all
nonempty K6_* options except exact K6_NO_USAGE_REPORT=true and
K6_INSECURE_SKIP_TLS_VERIFY=false; no debug/body logs, cloud/output or
alternate config environment overrides. Script options pin hostname to
127.0.0.1, TLS verification on, no redirects. Every GET and POST checks
actual response remote_ip=127.0.0.1 and remote_port=18443; failure stops
before accepting authenticated or denial evidence. Before any k6 process
the reviewed hosted harness must prove exact mounted cert/CA chain (local
trusted certificate fingerprint), alias loopback DNS and port/binding,
active non-loopback firewall block, exact k6 executable and fixed CLI
allowlist (no debug/export/config/host override; only exact aggregate
summary file under owned report path and no usage report). Child env
markers ITEXAM_G3_HOST_PROOF=127.0.0.1, ITEXAM_G3_NETWORK_PROOF=loopback-only,
ITEXAM_G3_CERT_SHA256=<actual pinned local fingerprint> are assertions
required from that harness, not proof by themselves. CLI/env precedence
means no script alone can authorize activation. Official k6 options:
https://grafana.com/docs/k6/latest/using-k6/k6-options/reference/
and response fields: https://grafana.com/docs/k6/latest/javascript-api/k6-http/response/.

Exact denial requires one normalized validation-summary-errors and exactly
one li containing the complete generic message; reject additional text,
multiple summaries or account-specific suffix. Synthetic seed sets a
unique fake FullName `QA login <synthetic username>` per account, and
protected Exam GET verifies exactly one existing student nav profile
workspace-user-name matching that VU's expected marker alongside logout
CSRF/session access. No app runtime change, no marker/username/cookie/body
emitted in artifacts. Aggregate valid_login_identity_ok must equal all
expected students, scoped SQL checks exact synthetic display marker and
hash/session/identity set. This detects cookie/identity mixups, not just
aggregate session count. Offline six Python tests, Node exact guard/
denial/identity check and k6 syntax PASS; actual approved harness still
pending, do not activate.

**Decision: high-cost SEC08 path deferred by project owner.** The explicit
600,000-iteration upgrade cohorts in this historical tool-only branch are
not approved for runtime or deployment. Isolation/identity/denial guards
above may be reused for a separate existing-password-only HTTP candidate
after its exact measured service gate, with no rehash. Do not activate
these high-cost fixture modes or infer the owner accepted their latency.
