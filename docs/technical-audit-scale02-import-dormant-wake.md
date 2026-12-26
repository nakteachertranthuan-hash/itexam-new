# SCALE-02 dormant one-wake coordinator

No application startup, scheduler, public invocation, config flag, activation
marker, UI, controller, host deployment or real-data operation is included.
Legacy import behavior is unchanged. Exact migration 49 is unchanged.

## Work bounds and security contract

A fresh context is used for each owned SQL primitive. The wake scans at most
16 due metadata records (global admitted cap), never workbook/PII/code data in
selection, at most one claimed batch of 50, and at most one terminal retention
action. An interlocked same-object guard prevents overlap; independent
instances arbitrate through the existing SQL lease, not shared memory.
The 45-second selection budget stops starting more operations, not an
in-flight transaction; underlying SQL and existing known-rollback fallback
remain bounded per operation. One failed/corrupt job does not block scanning
other eligible jobs. A claimed unreadable/uncertain job retains its lease and
will not be retried this wake. An explicit user cancel is not application stop.

Exact immutable owner/school/destination/year/session/stamp digests reconstruct
the authority from SQL. Every claim, preparation, commit and release uses the
existing owner/role/stamp/school and exact job/lease checks, current SQL UTC,
no auth/session touch. Proven cancel/revoke/deadline/destination loss stops
only pending rows through the existing terminal transition; stale prepared
class/subject scope may be stopped only after exact digest, pending row,
current owner, job, lease and scope reproof in the same SQL lock/transaction.
Existing receipts/accounts are never undone.

Successful committed continuation verifies authoritative input digests and
outcomes, releases its exact still-live lease and becomes due after one SQL
second; terminal completion does not release anything. Uncertain commit or
rollback observes only authoritative ledger state (pending/committed/mixed/
stopped/unavailable), retains lease, never repeats that execution. On natural
expiry the normal fresh claimant sees only durable pending rows. Lost key,
invalid HMAC/cipher or SQL/config uncertainty is not proof of a terminal
failure: keep pending ciphertext; do not manufacture errors or purge input.
Malformed unreconciled metadata is held, not repaired. The deadline remains
24 hours; no deadline/lease spoof or automatic code reissue.

Maintenance rotates eligible terminal job IDs, one purge or metadata deletion
per wake, exact existing 30-minute receipt/7-day metadata gates and budget lock.
No account deletion. All outcomes returned as fixed aggregate states, no raw
SQL/crypto exception, key, workbook, names or activation codes.

## Private synthetic acceptance

- Two independent contexts/wakes compete; live lease denies another claimant,
  first max50 commits, stale continuation release denied, final3 exactly once.
- Actual SQL update-trigger fault rolls back account and receipt; a deliberate
  lost reply after actual successful commit observes committed; no immediate
  replay; actual natural SQL lease expiry then outstanding rows exactly once.
- App stop is not user cancel; cancel after first50 stops only3, owner revoke,
  synthetic past deadline, destination inactive and stale class scope stop.
  Tampered unreadable envelope remains pending; unreconciled oldest job
  untouched while healthy job completes. One retention action per wake,
  accounts remain unchanged.
- Existing OS/process/key/999/29/mixed1000 tests still mandatory.
- Pending actual exact Windows CI. This is not evidence of an active worker,
  actual IIS recycling, multi-node deployment, authorized HTTP/UI or rollout.
