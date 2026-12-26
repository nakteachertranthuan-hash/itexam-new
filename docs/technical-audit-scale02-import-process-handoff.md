# SCALE-02 dormant process handoff proof

This candidate adds only a test executable child mode and private synthetic NUnit fixture.
It uses the exact existing dormant ledger/protector/parser/batch/lifecycle code and
unchanged raw migration 49. No controller, public endpoint, worker, UI, hosted
site, live data, actual IIS recycle, shared runtime integration or deployment.

- Exact hosted Windows LocalDB fixture derived from the existing synthetic
  user-import test catalog. First child commits 50 of 53 workbook rows, then
  deliberately exits before handing off any result. Parent proves 49 users,
  one error, three pending rows and exact retained receipt bytes.
- Separate wrong-key child has the exact owner/session/stamp/job/live lease but
  fails all protected pending reads; no error receipt or account is created.
  Parent checks untouched SQL rows/counters/lease. A replacement claim cannot
  steal the live lease. Wait for actual SQL lease expiry (120 seconds maximum,
  bounded poll 130 seconds; no SQL time or expiry modification).
- Fresh same-key child claims remaining 3 rows and deliberately exits after
  final commit before download. Exact first receipts/accounts unchanged.
  Terminal 51 created and two error rows, 53 immutable encrypted receipts,
  zero pending, original one randomly salted 10k job password hash, no duplicate.
- Separate wrong-key child cannot retrieve any created or error receipts.
  Fresh same-key child recovers exact stored receipt bytes and checks every
  activation code against its existing SQL hash. Parent verifies all rows,
  counters, leases, receipt expiry, ciphertext, account/hash and counts unchanged.
- Child modes require exact nonce and parent process/named local event and an
  owned temporary executable/config directory. Only synthetic derived LocalDB;
  no arbitrary SQL, host, path or commands. Generated wrong keys remain in
  private child config; all five child executable/config folders removed and
  checked. No key, code, SQL connection or workbook/receipt data printed or
  included in artifacts; exit categories only.
- Pending until exact guarded Windows CI and independent XML verification.
  Even if green, UI/worker, real IIS/recycle, authorized status/download,
  key loss operational policy, deployment and restored-data rollout remain HOLD.
