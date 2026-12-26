# SCALE-02 default-off server/worker slice A (not activated)

No production latch creation/removal, deployment, UI update, real data, or
live host invocation. Exact migration49 unchanged. Existing current password
10k and cap5 unchanged; no password writer change. Stage B versioned UI and
isolated HTTP/IIS proof must precede rollout.

## Durable gate and activation prerequisites

- Missing/false AdminImport:DurableEnabled + **proved absent** DB latch and no
  durable job history = legacy. True flag alone or malformed flag/latch/schema,
  hidden metadata or SQL failure = blocked; never use legacy as fallback.
- Future one-time DB-level extended property ITExam.DurableStudentImport.v1
  exact value 1 remains latched even if flag false or job tables are rolled
  back. False/absent flag with exact latch and schema49 = paused new admissions,
  read/drain already accepted durable jobs. True = enabled. Missing latch with
  retained durable history = blocked.
- Runtime never creates or removes latch. Separate reviewed operator rollout
  must verify exact SQL migration49, SELECT/CRUD scoped permissions on ledger,
  VIEW DEFINITION at database scope (absence must be provable), worker and
  MachineKey on all upgraded nodes. Drain every old process-local legacy job
  and collect receipts first; old binary unaware of latch cannot safely coexist.
  Future operator latch action needs exact exclusive SQL transaction app lock
  ITExam.AdminStudentImport.Activation.v1 on the intended DB. New legacy bulk/
  single-user transaction and durable admission take shared lock then recheck
  gate in same transaction, not merely controller flag. No marker removal or
  legacy rollback after activation; pause, finish/reconcile/purge, separately
  reviewed recovery. No database grant or marker operation performed here.
- Application startup queues bounded gate probe only (legacy-known-absent
  registers no timer). Activated marker registers one in-app IIS worker, each
  5s callback checks latch and runs one bounded wake with app-stop token.
  Paused still drains, no Drive/Google/provider credentials. QA isolation denies.
  Startup transient failure gets up to 3 probes; if unresolved, no worker;
  next explicit successful durable POST/recycle probes again. Status GET is
  read-only (no worker enqueue). IIS sleeping means no processing guarantee,
  durable lease recovery on wake; no new external/paid infrastructure.

## Exact HTTP contract

Inherited current Admin auth verifies database stamp/session/device. Durable
authority uses only current server session identity, exact school/year and
session/stamp digests; no caller row/identity. Existing auth policy unchanged;
UI must bound auto-poll to open/visible modal and stop hidden/background polls.

- PreviewImportUsers POST multipart file, schoolId, schoolYear,
  protocol=durable-v1 and CSRF; returns Protocol, Ticket (opaque 15m),
  TotalRows/ValidRows/ErrorRows/Rows (no codes).
- ExecuteImportUsers same POST plus exact ticket; authenticated exact reuploaded
  bounded XLSX digest and ticket nonce first lookup authoritative old admission
  before canonical reparse. New nonce still verifies full current canonical
  digest. Same ticket old job wins even if usernames now exist. Unknown/admission
  denial only authoritative re-read once, never blind create. Old no-ticket or
  stale protocol denied after latch, including paused. Missing flag+latch
  known absent keeps legacy route shape.
- ImportUsersProgress GET id/schoolId/schoolYear/protocol; ImportUsersCurrent
  GET same scope without id. Aggregate only: Protocol, Id, Total, Processed,
  Created, Errors, Stopped, IsTerminal, CanCancel, CanDownload, State. Same current
  authorized reauth owner/current destination can see aggregate, no historical
  session/stamp sensitive fields. Foreign/revoked/cross-scope denied. No codes,
  tickets, row content in GET. Modal server mode legacy-v2/durable-v1/
  durable-paused-v1/blocked. Exact Stage B UI pending.
- CancelImportUsers POST id/schoolId/schoolYear/protocol + CSRF, exact current
  original session/stamp only, pending future batches, no account undo.
- ImportUsersActivationWorkbook POST same, CSRF, exact terminal unexpired
  30m original session/stamp only. Bounded XLSX or generic conflict, never
  credential JSON. All action responses no-store/no-referrer.
- Private created result cipher adds exact school/class/subject/role/stamp
  metadata. Old format lacks proof and yields code-empty stale state. Current
  exact account must still match scope, role, names, stamp, class/subject and
  unconsumed original activation hash; decrypt/verify outside SQL lock, final
  exact receipt+current facts/TTL/owner reproof before issuing. Missing/reset/
  transferred/deactivated/deleted/changed account = redacted blank code row;
  no outdated PII/codes. Any key/cipher issue = no partial download. Original
  five-column MaKichHoat layout retained; separate TrangThai sheet maps row
  ordinals and localized error/stopped/stale status. No automatic code reissue,
  existing explicit role-authorized recovery action unchanged.

## Private evidence gates (pending exact CI)

- Synthetic separate DB marker only; known absence vs hidden metadata,
  flag-only deny, paused, history missing fail closed, shared lock blocks
  exclusive marker, actual legacy SQL write after marker fenced.
- Actual 53-row private workbook, exact ticket replay after first50 accounts/
  errors committed, paused drain/read and new admission deny, other scope/
  owner/session/file denied. Exact authorized XLSX 51 codes against original
  SQL hashes; reset/consumed/deactivated/class transfer/deleted five stale
  entries code/name redacted, unreadable cipher/expiry/reauth deny; explicit
  paused cancel and no automatic reset/account mutation beyond intentional
  synthetic fault fixtures. Missing marker with retained history blocks.
- Admin class + sensitive POST/CSRF reflection checks; all previous worker/
  process/999/29/1000, original 10k/cap5 and regressions remain mandatory.
  Actual isolated HTTP/CSRF, browser version/preview race, protected IIS recycle,
  operator permission/latch plan, all-node rollout and real host remain HOLD.
