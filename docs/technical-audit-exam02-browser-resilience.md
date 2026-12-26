# EXAM02: frozen timeout payload and browser resilience

Scope: exact TakeExam inline JavaScript, extracted without implementing a second
client. The synthetic harness uses deterministic clock, per-client storage and a
controlled AJAX transport with a CAS model, not an IIS/SQL or real Google connection.
The existing SQL test suite independently verifies server revision semantics.
Native Chromium gate runs the same extracted code in a network-denied local document.
No actual student answers, credentials, hosting requests, browser account or production data.

Reproduced regression: a pending answer A/base r is frozen at expiry; its exact
ACK arrives before jitter ends. Previous client rebased A to r+1 in the timeout
snapshot, causing redundant final write to r+2 despite only r+1 ACK. Remove A
only when frozen bytes and base match its ACKed request. Newer frozen B still
rebases to r+1. An already serialized final payload retains its original base and
server exact-byte replay rule prevents an extra write. No deadline or server
grading policy changes.

Test command: node itexam-v2.Tests/ExamAnswerResilienceTests.js [--browser].
Before patch, the same test fails on the frozen exact ACK regression.
Scenarios: immutable lost-ACK replay with buffered edit; reload after committed
but unacknowledged earlier choice; stale reload shows server answer and requires
explicit selection; two-tab actual client shared-storage simulation; explicit
accept-server submit; stale manual final rejection; timeout ACK same bytes
before jitter; timeout ACK older bytes rebase; ACK after dispatch immutable wire
payload; timeout stale final preserves latest server ACK; bigint precision;
lost receipt and bounded reconnect retry/no automatic retry after grace.

Limits: mock network does not claim actual jQuery form encoding, HTTP transport,
IIS lock scheduling, browser real multi-tab storage events, actual concurrent
network processes, or end-to-end SQL receipt reconciliation. The timeout grace and
one reconnect retry are unchanged. Shared localStorage draft is best effort:
unsaved drafts may be lost across competing tabs, unlike server acknowledged data.
Release still requires synthetic authenticated isolated HTTP cases on integrated
candidate, real two-tab UI/reload/offline/receipt recovery, timeout burst, and
k6 + SQL reconciliation with exact ACK evidence. No new auto retry after deadline.
