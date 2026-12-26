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

## Measured combined baseline (keep failures visible)

Exact benchmark head `64d6cde0a0d2db0f329ea7243bc179a274c0d5d0`,
run [51924980497](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51924980497):
1,055 other tests passed; login scale test failed at 100. At 30 legitimate
same-peer requests, 30/30 admitted, p50/p95/p99 4,161/4,483/4,499 ms,
210 SQL commands, zero SQL errors. At 100, 38 admitted and 62 operational
denials, p95 5,325 ms, 73 lock/deadlock/timeout errors observed in aggregate.
150, mixed and cooldown were not run.

Same exact application runtime, diagnostic test-only head
`e911fd7bc68bd523ed917b361471b2205d0c353f`, run
[51926181665](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51926181665):
on a different runner, fail already at 30 (26 admitted, 4 operational denials,
p95 3,791 ms, batch 3,838 ms). All four SQL errors were
**rate-reserve SQL51020**. Command p95: reserve 3,293 ms; release 2,257 ms;
cleanup 505 ms; user row lock 58 ms; credential projection 14 ms.
The 3-second shared SQL application lock was contended. This is consistent
with a client-side EF transaction awaiting scheduled continuation before
commit while CPU-bound KDF work competes for the same runner; do not assert
exclusive causality until the measured server-side commit-before-result
candidate comparison. 1,055 other tests passed, including exact password
reset/rename/reassign stale-proof denials. Subsequent tiers not run.

Independent remediation by G1 owner keeps all quota, generation, timeout
and lock ordering semantics; moves reserve/release BEGIN/COMMIT to autonomous
SQL batches, copies generation rows into a table variable and commits before
result delivery, rolls back on error and verifies genuine SqlClient attention
clears earlier locks, rejects caller-owned/open or implicit transaction
sessions, and closes only the connection it owned. Combine only reviewed
exact green runtime and tests, compare per-stage SQL timings/codes and
runner variability. Initial scheduler queue and service-after-initial-queue
p95 and admitted/request throughput are also reported; these are not the
exam submit SLA.

Known true-proof denial (disabled/unactivated/transfer) still follows the
G1 reservation-release policy, and repeated known correct proofs otherwise
can consume CPU without accumulating wrong-proof count. This is a separate
resource and policy tradeoff, not solved by CNG or SQL lock remediation.
Do not claim defense against every CPU-pressure case. Actual target proxy/
forwarding topology and native provider capability remain unverified:
transport-peer keys must not trust arbitrary forwarded headers, and a proxy
address shared by all schools may collapse buckets. No release authorization.

Rebenchmark uses exact independently reviewed G1 server-batch runtime/test source
`476d205a030bec216e08ac231601f7b39a7a5238`, CI 51927992086 PASS.
No quota, cap, timeout or migration changes. Only required System.Transactions
framework references merged; benchmark branch workflow guard retained.


## Server-side transaction rebench result and isolated CPU gate candidate

Exact server-batch combined head `027185880029267c4270bbba072d1b4389fa65af`,
run [51928614088](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51928614088):
1056/1057 tests passed; the remaining combined login burst failed. At 30
legitimate same-peer users, 30/30 admitted, p95 2,585 ms, no SQL error.
At 100, 95/100 admitted, p95 7,666 ms, CPU 30.296 seconds over 7.830 seconds
batch (~four cores busy), only 18.7 ms initial scheduler queue p95. Five
reserve and twelve release SQL51020 errors remained (reserve command p95
4,213 ms, release 3,698 ms). This improves earlier 38/100 admissions and
73 SQL errors but is not release-safe. 150/mixed/cooldown not run.

New isolated CPU resource gate candidate (parent authorized, no deployment):
after autonomous durability reservation and before any synchronous KDF
(including dummy or legacy top-up/new hash proposal), asynchronously acquire
a process-local CPU permit. At most two active proofs (one on <=2 reported
processors), at most 300 outstanding active+waiting, maximum wait 60 seconds
**and never longer than the earliest returned reservation expiry** (short
burst anchored window often makes effective wait <=30 seconds). Immediately
recheck UTC expiry/cancellation before proof. No SQL or remote call while
holding the permit; dispose it before user-row transaction or reservation
release. No Task.Run, no changed rate quota or SQL lock timeout, no security
cache or multi-process authorization assumption. Multi-process CPU capacity
and SQL/app UTC synchronization need target review.

Explicit unused-reservation release is separate from verified proof release,
using the existing same-generation SQL decrement exactly once. Overload,
timeout, cancellation or expiry before any proof refunds only its own
unused generation, not previous failures. Any actual KDF start followed by
wrong/stale/cancelled proof remains charged; verified exact locked proof
uses the existing G1 release path. No retry after uncertain decrement.
Client disconnect token is used on supported IIS; unsupported providers
fall back to the finite resource/expiry wait. Lease owns exactly one permit,
double disposal is safe, queue full/cancel/timeout do not leak outstanding
slots. Known true-proof denials continue existing G1 semantics; this is a
resource guard, not a complete denied-proof budget policy.

Mandatory tests characterize queue full, timeout, expiry, cancellation,
double dispose and no permit leaks. Actual private SQL test confirms gate
denial/cancel/timeout refund leaves a prior real wrong proof charged,
no account/hash/session mutation, then correct proof upgrade and admission.
Benchmark reports initial scheduler queue, actual KDF admission wait,
derivation, total login p50/p95/p99, admitted/request throughput, CPU and
stage SQL numeric errors, no addresses/identifiers; stop at first legitimate
denial or SQL error. A 150-user expiry/resource-denial failure is evidence
to evaluate pre-reserve bounded admission or throughput, not to lengthen
security windows to force success. The 60-second absolute bound is not a
customer SLA. Native writer remains HOLD until all combined/full IIS,
target native/trust and proxy topology, denied-proof pressure and release
review gates are met.

Monotonic-expiry follow-up (separate exact candidate, not evidence from the
previous wall-clock experiment): server reserve output includes its own
admission timestamp alongside each exact generation expiry, after autonomous
commit. The application computes earliest expiry minus admission solely in SQL
clock domain, subtracts the complete monotonic Stopwatch interval starting
before reserve request and through cleanup/queue, plus a 1ms datetime2(3)
rounding margin. Nonpositive/malformed budget denies before proof and refunds
unused exact generation; no host wall clock comparison, no SQL in gate.
Cancellation is checked once more immediately after the user-row lock before
proof release or domain mutation (native work already performed stays charged).
This guards ordinary cross-host app/SQL time skew; host monotonic clock and
SQL wall-clock jumps still require target preflight. No quota, timeout, migration,
authorization, or KDF work-factor change.

Original CPU gate exact head 87330f25520dba0925934fd5113ea804c63b94d2,
[CI 51930303781](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51930303781):
1059/1059 PASS, no skips, and all same-NAT 30/100/150 admitted (50% legacy
upgrade), zero SQL or lock errors, all session/hash/bucket reconciliation.
Batch total p50/p95/p99 latency ms 3413/6227/6238, 10280/19723/20598,
15435/29049/30318. KDF queue p95 ms 5579/18844/28046, derivation p95
469/461/447, throughput 4.81/4.85/4.95 logins/sec; SQL commands
210/700/1050, reserve p95 173/340/398ms, release p95 9/5/4ms.
No leaked permits. Mixed 30 legitimate admitted and both 12 wrong/unknown
groups denied (each eight actual proofs, four quota-blocked); suspicious
NAT 30 admitted in two waves, hostile burst 20 denied (15 proof, five quota)
and independent school 30/30 admitted, real recovery after 14.287s
while long suspicion preserved. SQL identity/stamp/hash upgrades, no extra
exam attempt/answer/transfer, correct bucket decrements verified.
This is private SQL/service evidence, not satisfactory end-to-end login
latency or real hosting capacity; 150 queue p95 28s is near the 30s burst
expiry. Conservative monotonic proof budget requires exact repeat.

Independent targeted edge test head 686a4941e6ab8c7c14b11c4714bad41d8134e88e,
CI 51930761399 PASS 16/16, prior-charge and generation rollover tests
now carried into monotonic follow-up. Real queued SQL expiry denied before
proof with old counts [2,2,2,2] -> [1,1,1,1], subsequent fresh wrong
[2,2,2,1]; canceled old-generation waiting request preserved fresh burst
expiry and charge, counts [2,2,2,1] -> [1,1,1,1]. No session/hash mutation.

Exact monotonic/cancellation head 0485c89d07b3ead4435fd8afa785ded6d6330067,
[CI 51931403081](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51931403081):
1061/1062 PASS; full service ramp failed at 150. 30/30 p95 6.121s,
100/100 p95 19.494s, 146/150 p95 29.378s: four ReservationExpired before
proof, KDF queue p95 28.394s, no SQL or lock errors, no leaked gate permit,
strict expiry is functioning. Mixed/later stages not attempted in that run.
Independent real SQL expiry (-72ms at returned denial), mixed-generation
refund, disconnect-before-row-mutation, other regression tests all passed.
Do not extend generation duration/max wait, weaken KDF or release incorrect
proof to manufacture success.

Separate outer ingress candidate (lab-only) has adaptive maximum four
active whole local sign-ins, at most 300 outstanding active+waiters, finite
60s queue deadline. Queue before any local provider validation/credential
SQL/reservation or KDF, return generic denial without touching SQL or
consuming a rate quota if resource queue full/timed out/disconnected.
Idempotent outer lease held through admitted service work including exact
generation release, never a SQL transaction while awaiting outer slot.
Inner KDF-only gate remains max2, strict monotonic reservation lifetime
and exact cancellation/unused refund unchanged. No quotas/SQL timeouts,
schema, migration, password algorithm/work factor, or connected device
guard semantics changed. Relative to SQL throttle cache, outer queue is
per-process resource admission only; it cannot establish per-school
fairness or prevent generic overload denial if hostile traffic fills
the bounded global queue. Test mixed abusive pressure and independent school,
do not claim absence of arbitrary hostile starvation. Actual target proxy
topology, multiprocess sizing and IIS end-to-end latency remain HOLD.

Actual isolated service test holds outer gate, rejects queue-full,
queued cancellation and timeout and verifies zero EF SQL commands/no
proof/account/session/hash/bucket mutation, subsequent valid proof and
quota reconciliation. Ramp 30/100/150 and mixed/second-school/cooldown
must run without SQL errors, all sessions and hashes reconciled. Separate
all-current and all-legacy cohorts characterize repeated current-password
cost vs first upgrades, verify current hash unchanged / legacy random
salt upgrade distinct. Report outer queue separately from inner KDF
queue and prove both outstanding counters zero. Stop each independent
ramp on legitimate denial or SQL error, preserve all failures. The
60s pre-reserve admission limit is a resource bound, not a login SLA.

Outer ingress candidate exact b4358f1c7619e0e5f68da8cfdf60bc7ecbc4c3f8,
CI 51932729119: 1063/1065 PASS. Alternating legacy/current burst 30/30
p95 6.049s,100/100 p95 18.898s, 148/150 p95 30.262s; two strict
ReservationExpired before proof, ingress queue p95 29.800s but inner
KDF queue only 0.417s; zero SQL errors/leaked permits, reserve/release
p95 197/199ms. Fixed shared generation boundary still matters even after
outer queue. Later mixed/hostile steps not reached in this run.
Independent all-current 30/100/150 all admitted, p95 5.870/18.771/27.820s,
all-legacy 30/100/150 all admitted, p95 5.739/19.112/28.897s, all exact
session/hash/bucket/exam integrity checks PASS, zero SQL errors/leaked
permits. Both bounds unchanged; neither cohort establishes accepted login
latency target. Second failing assertion was old pre-canceled fixture
expecting inner Cancelled while outer correctly rejects before proof
(NotStarted, outer Cancelled). Correct the obsolete test expectation,
preserve earlier failure. Do not consider runtime release-safe.

Fresh-generation rollover experiment (lab only, no change to CPU2/outer4,
quota/caps/windows/schema/timeouts or work factor): only a first
unused KDF lease with genuine reservation expiry can attempt a fresh
normal SQL reservation. Cancel/full/timeout/actual proof/SQL failure/
ambiguity/normal quota denial never retry. Identical policy for known,
unknown, inactive or transfer request before ANY proof, no extra dummy
KDF outside durable quota. Exactly one confirmed unused decrement using
the same four ordered app locks and generations. For rollover only,
SQL validates each existing unchanged generation still has an outstanding
charge; a missing/replaced old generation is allowed as a no-op only
after its own SQL expiry. Expected exact update row count, transaction
commit, positive acknowledgement and owned connection close mandatory;
uncertain response never retries or falls back to a second decrement.
Old reservation marked refund-attempted before await; finally cannot
repeat it. Read-only SQL clock proof (one bounded wait/recheck if needed)
confirms real earliest old expiry before new normal reserve. Re-resolve
same canonical alias/ID/hash/stamp exactly; changed identity fails closed.
Original monotonic ingress deadline still applies before fresh reservation
and proof; no proof once deadline elapsed, no third reserve ever.
Connected authentication/device/activation after actual proof remains
the existing domain policy; wrong/unknown/real canceled proof charged.
Prior generation test with shorter outer deadline still rejects.
Separate real private SQL scenarios correct/wrong/unknown/disabled,
alias changed, canceled during expiry check, quota full, uncertain refund
and second expiry verify exact reserve/refund/ordinary release counts,
one actual proof maximum, no third reserve, no stale session/hash mutation
or decrement of another generation. Full mixed and both all-current/all-
legacy service cohort ramps report exact fresh retry count/clock and
confirmed refund SQL command stages without identifiers or secrets.

Independent strict refund follow-up test-only head
f6c2f6abcece94c98c7c44f65cc589352232c217 CI51937024402 PASS; carry exact
strict replaced-generation and post-COMMIT lost acknowledgement tests
into final candidate. Also recheck original retry deadline immediately
after user-row lock acquisition before verified-proof classification or
domain mutation. Real independent SQL UPDLOCK fixture holds a started
fresh proof waiting past original deadline; generic rejection, charge
retained, no password/session/device mutation. No postcommit undo claim.

Fresh rollover first exact head 6db209e4d7ec894f4e3c905d80bfeaeb36490a5a,
CI51936438873 1074/1074 PASS no skips. Mixed alternating same-NAT
30/100/150 all admitted p95 6.260/19.306/29.028s, no fresh retry needed.
All-current30/100/150 all admitted p95 6.136/19.650/28.784s, zero fresh
retry. All-legacy30/100/150 all admitted p95 6.303/20.336/29.762s;
150 batch31.059s/p99 31.038s, two genuine old-expiry fresh normal
reservations, 1060 SQL commands vs 1050 without retry, zero SQL and
lock errors, all salts/hash upgrades exact. Outer queue p95 at 150
mixed/current/legacy 28.214/27.950/28.940s, inner KDF queue 0.432/
0.433/0.454s, no leaked permits. Mixed 30 valid admitted, wrong/unknown
quota-denied generic, suspicious school30 admitted one wave, independent
school30 admitted during 20 hostile, real short cooldown15.278s and
long suspicion still present. Nine actual rollover edge cases PASS:
correct/wrong/unknown/disabled exactly2 reserve/1 confirmed old refund/
1 proof; alias/cancel/uncertain only1 old reserve and no proof; quota
fresh normal reserve rejected before proof; second expiry no third
reserve, unused second refund once. Independent strict f6c2 target
29/29 verified, including actual normal replaced generation no-op
and visible committed release followed by lost ack with no second
decrement/proof. Exact under-lock deadline follow-up and full rebench
still required. Latency/hosting/actual IIS and worker topology gates
remain open; no deployment approval.
