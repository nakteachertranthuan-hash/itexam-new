# Isolated combined G1 throttle + SEC08 CNG login benchmark

**Benchmark only**; not a deployable release or PR/master promotion.
Base: reviewed G1 2333f6fcf03731256971cd07a994644e204891c5, CI 51923671505
(1042/1042). Exact native CNG + fallback health signal candidate
b287e9dd94f26cfc2c8c9aaf0ce4ef295b660448, CI 51923567296 (1044/1044);
native median 359 ms on that runner, prior 262 ms on a different runner.
Managed same-cost median 2352–2383 ms was not a capacity-safe writer.

Only the reviewed SEC08 helper/old-reader tests, PERF02 shared true sync/async
EF authorization checks, and necessary manual SignInLocalAsync integration are
included over G1. Project credential Id/hash/username/email; reserve the
unchanged ordered four-bucket distributed throttle before real or dummy KDF.
Perform KDF outside SQL transaction, then lock user and recheck exact ordinal
hash/username/email against projection before authenticating or releasing
this reservation. Preserve all active/activation/device/role checks. Upgrade
hash only in the device-admitted transaction; release verified reservations
after that transaction disposes (including valid proof of a disabled/transfer
account as G1 did). Wrong, reset-race, alias-race and alias reassignment do
not authenticate or release. No SQL collation or existing ambiguous
namespace resolution policy is changed; that remains under PERF05 review.
Concurrent rename/hash upgrade can conservatively deny and count a stale
proof rather than re-derive under the lock; user may retry.

Only private GitHub-hosted Windows LocalDB disposable catalog
`ITExam_Security_<run>_G3Login` with synthetic identities. Full ordinary
regression (no deployable overlay), then mandatory benchmark class:
- 30/100/150 simultaneous login service calls, distinct users, same simulated
  transport peer within each tier, 50% synthetic legacy and 50% current hash.
  Shared gate + independent contexts; latency includes scheduling queue wait.
  Report p50/p95/p99, batch wall, process CPU, SQL command/error/lock totals.
- Verify exact admitted identity, scope, one active stamp, upgrade state and
  zero residual successful reservations; no false positives tolerated.
- Mixed 30 valid + 12 wrong + 12 unknown from same peer; identical external
  denial body, rate bucket deltas prove expensive pair cap; no account/session
  mutation on denied requests.
- Explicit synthetic aggregate-pressure fixture exercises suspicious short
  burst policy: 30 valid users through bounded retry waves, hostile 20-item
  unknown spray, temporary saturated-burst legitimate denial, real short
  cooldown and correct recovery while long suspicion count remains. Record
  admitted/rejected behavior rather than hiding collateral delay.
- Verify no new exam attempt/answer/transfer rows from authentication-only
  workload. Existing real SQL answer/receipt and role/CSRF regression remains
  mandatory; the benchmark itself is service+SQL, not actual MVC HTTP.

Separate required gate before enabling SEC08 writer: full actual IIS local
login endpoint with CSRF/forms cookie/SQL session, same-peer legitimate +
hostile burst, 30/100/150 separately, correct redirect/protected route and
SQL reconciliation, 43-migration schema, bounded loopback-only synthetic
deployment, no real hosting or credentials. Confirm target IIS trust and
Windows CNG capability/health signal; fallback remains same cost and may be
too slow for shared hosting. Other password writes are included in ordinary
regression; measure reset/activation/import writer workload if they become
capacity concerns. Do not infer production behavior from any hosted runner.
