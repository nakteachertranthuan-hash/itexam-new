# SCALE-02 versioned import UI slice B (default-off)

Exact server-contract parent ff88caf8, no server/SQL/migration changes and no
activation, production, actual browser/HTTP/IIS, shared integration or deployment.

## Version and mode

AdminManage Index loads admin-import-users.js?v=3 and supplies UI version3.
Modal supplies exact version3 and server mode legacy-v2, durable-v1,
durable-paused-v1 or blocked. Missing/mismatched version or blocked mode
disables operations without network. Old cached v2 client cannot write a
durable job: server requires exact durable protocol/ticket and never falls
back after latch. Razor + JS must be deployed together, no mixed-node release.

Legacy-known-absent default path keeps existing recovery, table refresh,
activation download and confirmation semantics; same legacy visible/close
progress behavior remains unchanged. Legacy preview callback now binds
original File and destination/generation; confirmation double-click guarded.

## Durable UX

- Current scope is exact selected school/year; open/reload first asks
  authorized ImportUsersCurrent. No verified job permits new preview only
  enabled mode. Paused mode allows current/status/cancel/download as authorized,
  no new preview/start. Blocked does nothing.
- Preview sends same-origin multipart CSRF, protocol, file, school/year.
  Bind response to exact File reference, captured scope and generation;
  changed file/scope/hidden/closed or late response drops ticket and rows.
  Render text only, no activation-code column content. Ticket exists only in
  memory. Confirmation freezes exact preview File/scope/ticket, rechecks
  after prompt, single Start POST even double-click. Server checks actual
  bytes/canonical ticket.
- Unknown Start (invalid reply, error, timeout) never retries automatically
  or regenerates ticket/nonce. Safe scoped Current lookup may monitor a running
  or terminal job, but NEITHER different terminal nor running ID proves the
  unknown nonce. Keep admission blocked, show aggregate only and prompt roster
  verification. While the original File/ticket remains in visible same-page
  memory, explicit confirmation may replay exactly that same authenticated
  ticket/File POST once (no new nonce). Only exact Start ACK clears uncertainty;
  expired/denied replay remains held. Scope/close/hidden/pagehide discard
  volatile File/ticket/confirmation handles, including BFCache; retain only the
  non-sensitive unresolved scope latch in the live page. Known exact job GUID
  only is permitted in sessionStorage;
  no ticket, workbook, row PII, activation code, result or localStorage.
  Reopen/reauth resumes current authorized scope via server, not hidden data.
- Visible durable polling at most 2 minutes/80 requests, one in-flight,
  15s request timeout and bounded reconnect. Close/hidden/scope switch
  aborts/invalidates stale read and removes ephemeral rows/tickets; never
  sends cancel. Reopen/discovery, malformed/401/403/failed read and unresolved
  nonce disable sensitive flags until fresh validated matching job; no stale
  permission from an earlier response. Explicit current exact CanCancel POST+CSRF after confirmation
  requests stop of pending rows only; wait terminal status, never delete
  prior accounts. Show Processed and Stopped separately, progress bar shows
  accounted rows; terminal refresh roster once per job.
- Download only terminal CanDownload true, same-origin nonredirect POST
  exact id/school/year/protocol/CSRF, no ticket or query. XLSX content-type
  and size bound (16MiB) before transient Blob link; scope/job/visibility
  recheck and strict non-aborted signal before and after Blob, revoke URL. No JSON codes in status,
  no automatic reissue, no stale/foreign download after scope/close.
  Exact same original session/stamp and current account reproof are server gates;
  reauth scope may see aggregate only. Generic failure guides verify/reconnect.

## Offline proof

AccountTableRefreshTests preserves all prior legacy behavior, test fixture
only adds exact mode/version markers. AdminImportDurableClientTests executes
production JS in deterministic Node VM with real FormData field recording,
controlled transport/timers/DOM/visibility, no network or real data. Cases:
version mismatch/blocked, stale scope/file/actual row counts, frozen one Start,
unknown old/different terminal/running Current never clears, explicit exact
same-file/ticket replay only (denial remains blocked), scope/pagehide recovery
handle disposal, fresh flags on reopen/401, hidden/bounded polling, paused
explicit cancel, aggregate/no download, receipt POST/blob/revoke and aborted
timeout/late scope discard, restore and malformed aggregate denial. This is offline DOM mock,
not actual browser or HTTP evidence. Independent review plus guarded Windows
Release/Razor and all prior 1260 SQL/tests required; actual protected IIS HTTP/
CSRF/cache/recycle/activation rollout still separate HOLD.
