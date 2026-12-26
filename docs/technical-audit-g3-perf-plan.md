# G3 verification and remaining capacity work

This branch is an isolated, non-deployment candidate based on Phase 1 commit
`5fbef53058892c7e7454daecfbb403edd9f77863`. Do not apply a migration or a
load test to shared hosting or a real exam database. The workflow branch
trigger is candidate-only and must not replace the main PR's trigger.

## PERF-01 / PERF-02: authentication request cost

MVC5 authorization filters are synchronous; the previous path blocked on an
asynchronous EF operation. Use a truly synchronous EF route for that filter and
retain asynchronous calls for asynchronous services. Both paths use the same
missing-session/account/role/stamp checks, conditional SQL touch, profile and
expiration rules. No stale distributed cache or interval relaxation has been
added. Full profile checks select only the fields that establish authorization
and update the session; credentials and unrelated fields are not retrieved.
The exact existing SQL command-count characterization and actual MVC
authorization checks must remain green. The new parity test verifies real sync
and async commands, including cached and refreshed checks, role change,
revocation, lock, expiry and incomplete profile. This is not a claim of improved
150-user p95 until an identical IIS lab run compares it.

The touch must continue to enforce the role, active account, security stamp,
active stamp, and idle cutoff in SQL on **every** call. Do not throttle writes by
returning a cached valid result. If write throttling is later measured necessary,
first define acceptable idle precision; test revocation and expiry at the
boundary. Reuse one known fresh verification inside the same request only
under a proven exact action policy. No auth caching across requests.

## SEC-08: password policy, reversible on data format

The password envelope is still `iterations.base64Salt.base64Key` with SHA256.
Policy V1 was 10,000 iterations; candidate V2 uses 600,000. The existing binary
can parse both without resetting passwords (tested with the previous derivation
algorithm). Existing activation codes keep their separate cost. Parsing rejects
malformed records, excessive stored hash length, and cost above 1,200,000;
no unbounded cost can be selected from a corrupt stored hash. Local login uses
a current-cost dummy derivation when a stored credential is absent/malformed
and tops up a failed low-cost proof, to reduce timing differences. Derivation
is outside the transaction and the exact hash is checked under the user-row
lock. Replacement is persisted only in the device-admitted login transaction,
not on wrong, inactive, unactivated or blocked login. A forced concurrent reset
between projection and lock must deny stale proof.

Release gate: do not promote the new writer policy until the G1 distributed
rate limiter is integrated ahead of all local-sign-in KDF operations. Benchmark
warm and cold median/p95 CPU and wall time for legacy proof, current proof,
wrong known/unknown account, and first-login upgrade under allowed school NAT
bursts on an isolated IIS host. Compare 30/100/150 legitimate login scenario,
concurrent capped wrong attempts, CPU/memory/thread counts and rejected account
distribution; no real student data. Verify that legitimate attempts are not
starved under the rate limits. Do not equate the small KDF timing test or
ordinary existing-session exam-load results with login capacity. Old binaries
read V2 hashes but their old login path holds the row lock during derivation:
rollback compatibility is correctness, not capacity. Do not disable the rate
limiter or leave mixed writers active during a rollback.

## PERF-04 / PERF-05: plans before indexes

The current SQL lookup applies `LOWER(Username)` / `LOWER(Email)` with an OR,
despite separate unique indexes on the untransformed columns. EF's existing
predicate and the direct-equality alternative must first be measured, not
assumed. `IdentityLookupPlanMeasuresSyntheticReadsBeforeAnyIndexChange` creates
a separate guarded private test database with 4,098 synthetic accounts (no
passwords), collects actual execution plan operators / logical reads,
database collation, and positive cross-username/email ambiguity evidence. It
compares direct equality but does not change the production predicate:
case-sensitive and locale-specific collations may not be equivalent. A count
of the existing indexes is inventory only; no new index is proposed until
execution-plan evidence and target data shape are known.

Required next measurement on a dedicated clone of target SQL2016 compat130
with review-approved, non-identifying aggregate output:
1. Collation of database and both identity columns, unique/filtered/computed
   indexes, row counts, aggregate duplicate normalized username/email,
   cross-namespace overlap, and null/whitespace counts. Never print values.
   A collision must not trigger automatic account merging. Freeze the policy
   for ambiguous legacy lookup (recommend fail closed rather than arbitrary
   `TOP 1`), and test case, accents, Turkish I, Unicode, trim and linked
   Google identity parity.
2. Capture actual plans and logical reads for frequently used auth, autosave,
   receipt/submit, attempt-start/active lookup, practice jobs and expiry
   claims using synthetic fixtures that represent observed cardinality,
   and compare write amplification and lock waits. Do not infer benefit from
   an index suggestion or a tiny fixture. Existing answer and attempt indexes
   already cover business keys.
3. If a computed normalized column/index is beneficial, use SQL's existing
   collation/lower expression semantics, additive migration and a matching
   query. Validate generated SQL, execution plans, concurrent uniqueness,
   alias collision inventory, login/Google/password reset/admin import
   contracts. Assign one shared migration owner and rehearse Up/Down on a
   disposable copy; do not execute against production from this branch.

## SCALE-02: durable account import

Current import job transport is `HostingEnvironment.QueueBackgroundWorkItem`
plus `MemoryCache.Default` and a process-local gate. The importer already
validates workbook contents and persists users in bounded batches, with
per-row fallback on uniqueness/FK conflicts. These are real safeguards but
not durable job state. An app pool recycle can lose progress, per-row error
and activation export even if some user rows committed; retry is not guaranteed
to return the original job. The result carries activation codes and the XLSX
export. **Do not move it as plain JSON or cleartext workbook into the job
table, write it to public storage, or send it through SignalR broadcasts.**

This candidate's narrow safety slice binds cached job result and duplicate
join to the exact authenticated security stamp as well as user/admin/school
and ASP.NET session ID, and revalidates the queued owner at execution start.
It does not implement durable recovery or batch-level leases. After a login
change, old result cannot be retrieved even if ASP.NET reuses its session ID;
authorized admins can inspect existing account rows and reissue codes by the
existing controlled workflow instead of trusting a stale import result.

Durable design (review before implementation):
- Add job identity, immutable owner/school/destination, workbook digest,
  idempotency key, status/attempt, lease/fencing generation, bounded heartbeat,
  aggregate progress and retention expiry. Only one active job per owner or
  per destination under a reviewed SQL uniqueness rule; recheck current scope
  and school at each claim and write transaction. Keep payload and credentials
  in an authorized private encrypted store with key management and expiry;
  no persistent cleartext activation-code exposure. If encryption/key recovery
  is not approved, persist non-secret results only and use explicit reissue.
- Persist row outcomes and imported user IDs in the same bounded transaction
  as account creation (including uniqueness fallback), keyed by job/row.
  Claim with update lock and generation; stale worker writes fail, retries
  resume only uncommitted rows. Never retry an entire workbook blindly after
  unknown commit disposition.
- Result polling reauthorizes the actor and filters the exact job scope;
  unauthorized roles, revoked stamp/school, wrong job ID and new browser
  cannot retrieve activation result. Keep cache/SignalR as notification only,
  with SQL the source of truth.
- Use a two-worker/recycle lab: same request key returns one job, two
  writers claim once, crash before/after row commit; resume/cancel, no double
  users or duplicate codes, no row lost, partial errors preserved and
  workbook export consistent. Verify ciphertext/retention/cleanup, no secret
  in logs or artifacts. Keep shared IIS in-app scheduling until real measured
  worker requirements justify separate hosting.

Do not add another queue migration before the current G2 lease/schema owner
coordinates the schema and migration order.
