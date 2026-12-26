# Dormant current-password 10k / five-attempt SQL + HTTP workload

Owner keeps existing PBKDF2-HMAC-SHA256 10,000 rounds, no automatic
rehash/reset/forced password change. Separate tool-only fixture uses only
fake random password (no actual student/default credentials), each fake
account has independent salt, exact 10k stored format. Explicit cohort
`current10k` only; valid 30/100/150, mixed 30 valid plus12 known wrong
and12 unknown. Each denied canonical account/pair must have exactly
5 actual proof charges, sixth through twelfth blocked, total long
network count10, no denied account/session mutation. Normal key limits
from final reviewed runtime required, no fixed school-wide long denial.
Exact valid and known wrong raw stored strings are compared by ordered
aggregate digest (no individual values printed); zero automatic rehashes.
All active valid stamps unique, exact fake account/role/school/class scope,
zero attempt/answer/transfer changes. Check response POST redirects only
local /Exam, same Forms+SQL session reaches protected Exam page and exact
existing student nav FullName unique synthetic marker per VU; no body,
cookies, usernames or IDs logged. Report request-to-response POST wall
latency separately from k6 HTTP timing, redirected protected GET HTTP
latency, protected-ready wall latency including per-browser identity
proof, total flow p50/p95/p99. These are student Exam-ready metrics, not
teacher dashboard/render latency or exam submit SLA. Any teacher dashboard
spot check needs separately scoped synthetic teacher and evidence; do not
reuse student result as its latency.

Exact reserved future hosted ref `refs/heads/refactor/technical-audit-g3-current-login-lab`,
pinned path RUNNER_TEMP/itexam-g3-current-login-pinned/schema/migration-ids.txt.
All prior G3 private SQL-auth, exact ordered 43+ schema/source/marker,
nonadmin role and no external row guards remain. Requires separately
approved exact runtime SHA/artifact lock, verified reusable raw binary
materializer, active firewall isolation + exact native host mapping/cert,
scoped SQL client secrets, exact runnable k6 binary/CLI allowlist.
No HTTP_PROXY/HTTPS_PROXY/ALL_PROXY (any case), no unapproved K6_*
options, exact no-usage-report true/TLS verification false insecure flag,
script hosts alias to 127.0.0.1:18443, each actual response peer exact.
Harness must prove OS/cert/firewall before supplying env markers; markers
alone not authorization. Exact one normalized generic denial item and
no suffix. No arbitrary exporter, output/body log, cloud runner, or
production domain. No actual reviewed lock, run workflow or activation in
this tool-only branch; proceed only after final measured current-cost
caps5 runtime and approved target lab. High-cost SEC08 branch deferred.
Offline Python guard/vector/summary tests and Node guard/syntax verified.

Separate teacher spot check tool (not part of student ramp): one synthetic
teacher at same approved private source/SQL/loopback/TLS with one assigned
class and an unassigned decoy in own fake school, fake subject, no real
students/exams/Drive/Google data or calls, current 10k hash and Google
prompt marked handled. `teacher_login_spot.py seed` and `reconcile`
require exact scoped catalog/source/manifest and fresh run; run before
hostile mixed tier with zero shared network/burst. k6
`teacher-login-spot.js` requires mode teacher-spot, cohort current10k,
STUDENTS=1, exact private host/env/firewall/cert guard. Valid local POST
redirect /TeacherDashboard only, protected server HTML teacher nav exact
fake identity, logout/dashboard CSRF, teacher page markup and only its
assigned class option, decoy excluded. SQL exact role/school/subject/
one assignment, active stamp/session, unchanged raw hash aggregate,
zero bucket/exam/answer/transfer changes. Report separate POST wall and
HTTP time, dashboard GET and server-ready wall, full flow as **one
sample**, not a p95 or client visual/spinner timing. k6 HTTP does not
execute browser JS or load external resources; real teacher UI-ready/
spinner performance requires a separate approved browser proof on same
isolated harness. Python seven offline tests, Node scope/syntax PASS.
