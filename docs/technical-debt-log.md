# Technical debt log — ITExam

Audit baseline: master `070a31a093cdec4a0eb1e8b2e9e9d31c17ab25d3` (25 December 2026).
Phase branch: `refactor/technical-audit-phase-1`. This log tracks deferred work and explicit product decisions, not fixed findings. Critical and high items should not be interpreted as accepted indefinite risk.

| ID | Severity | Status | Follow-up |
|---|---|---|---|
| SEC-07 | P0 conditional | VERIFY URGENTLY | Confirm all previously committed credentials and machineKey were rotated; never log secrets. Plan rotation outside exams. |
| SEC-01 | P1 | DEFERRED | Server-side HTML sanitization/context encoding, preserve interactive lesson sandbox. |
| SEC-02 | P1 | DEFERRED | Replace state-changing GET with anti-forgery POST. |
| SEC-03 | P1 | DEFERRED | POST access codes and rate-limit attempts; avoid URL leakage. |
| SEC-04 | P1 | PRODUCT DECISION (26 Dec 2026) | Retain anyone-with-link for Google practice/exam documents. Writer only during an authorized editing window; non-discoverable reader after verified submission/lock. Do not require named Google-account-only sharing. Anyone who receives the link may view the submitted document; this is deliberately not identity-bound access. See SEC-04A for remaining integrity controls. |
| SEC-04A | P1 | OPEN — ACL POSTCONDITIONS | Verify effective ACL (including inherited roles) and content restrictions after pause/expiry/submission; reconcile incomplete/ambiguous remote changes and ensure no effective public writer after lock. Keep capture/verification evidence separate from retryable reader-publication status; preserve anyone-reader product policy. Exercise failure/429/lost-response/lease races; see WORKER-02. |
| SEC-05 | P1 | DEFERRED | Generic client errors, detailed server logs, verify hosted customErrors/debug. |
| SEC-06 | P1 | DEFERRED | Local login rate limits; verify external WAF. |
| SEC-08 | P2 | DEFERRED | Benchmark and migrate password hashing with rehash-on-login. |
| AUTH-01 | P2 | DEFERRED | SQL integration tests for school/class/subject/ownership scope. |
| EXAM-01 | P1 | DEFERRED | Validate and normalize answer key schema before storage; guard grading. |
| EXAM-04 | P2 | DEFERRED | Define network grace policy; phase refactor preserves existing 30 seconds. |
| EXAM-05 | P2 | DEFERRED | Limit/validate answer JSON size and encoding. |
| PERF-01 | P1 | DEFERRED | Reduce redundant per-request session DB reads/writes without weakening revocation. |
| PERF-02 | P1 | DEFERRED | Remove sync-over-async authentication. |
| PERF-04 | P2 | DEFERRED | Measure execution plans and candidate composite indexes. |
| PERF-05 | P2 | DEFERRED | Normalize identity fields; eliminate non-sargable functions. |
| WORKER-02 | P1 | DEFERRED | Fence external effects during lease loss; cancel/reconcile cloud operations. |
| WORKER-03 | P1 | DEFERRED | Dedicated expiry sweep independent of dashboard traffic. |
| SCALE-01 | P1 conditional | DEFERRED | SQL-level uniqueness/locking for practice start across processes. |
| SCALE-02 | P2 | DEFERRED | Distributed import-job state, assess SignalR backplane. |
| ARCH-02 | P2 | DEFERRED | Composition root and DI, preserve DbContext transaction ownership. |
| BUILD-02 | P2 | PARTIALLY VERIFIED | Branch Windows CI/Razor and SQL integration passed at `092ad09` ([run #4](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51797784395)); general CI/CD and staging load tests still deferred. |

## SEC-04 product decision and residual safeguards

- `AllowFileDiscovery=false` keeps the link non-discoverable, not secret or restricted to a specific school/student. Link recipients can forward it. Active link writers are not individually authenticated by Drive link sharing; revision history is evidence about observed edits, not access control or proof of identity. ITExam's `AllowStudentViewResult` governs the application's score/answer-key/receipt/result responses and link disclosure; an already-known Google Drive URL remains governed by Drive ACL, not that app setting.
- Managed-file policy is non-discoverable anyone-writer while editing, revocation of writer during pause/expiry, non-discoverable anyone-reader plus owner-restricted read-only content after successful publication. No public writer or effective non-owner editor/commenter grant after confirmed locking. Named student grants may assist editing; do not replace the link policy with mandatory named-only access. A DrawIO domain-sharing-denial fallback to private application preview is an exception, not a reason to broaden writer access.
- Code review at `d25f2f37`: `GoogleDriveStorageProvider.ListDirectPracticePermissionsAsync` filters inherited-only grants; `SetSubmittedPracticeViewerAsync` and `RemovePracticeLinkGrantsAsync` do not universally reread the final effective ACL/content restrictions. `ExamPracticeService.TryPublishSubmittedArtifactAsync` logs reader-publication failures without invalidating captured/verified evidence. A failed publication is not itself proof of a surviving writer (managed exam lock removes edit grants first). Record an independently retryable/observable reader-publication result, reconcile effective permissions and content lock before treating publication/lock as verified, and retain capture evidence. Do not relax the submitted-reader policy or assert inherited writer exposure without evidence.
- Local Workspace QA Docs practice/mixed-exam happy-path lifecycle, one controlled local-process recovery, and subsequent owner-only cleanup passed; see PR #163. Browser editor/identity, real 429/failure and inherited-grant/read-back postconditions, full IIS/Plesk recycle and load gates remain open. QA temporary decrypted key copies were removed and verified. The owner has chosen to retain the original QA key and its DWD authorization until project completion; final scoped revocation remains pending. This is not production credential rotation or permission to run unrelated integrations.

## Phase 1 follow-up

- WORKER-01: Verify deployed IIS start mode, preload, idle timeout, SQL session, and recycle recovery; code-level durability does not imply uninterrupted execution. Dedicated worker only if operational checks fail. LocalDB queue/fake Drive SQL integration passed in run #4; local live Drive lifecycle passed later (PR #163). Full hosted IIS/Plesk recycle remains NOT RUN.
- ARCH-01: Extract focused services incrementally; retain facade, test transaction boundaries before moving grading/submission. Large Drive/teacher/practice services remain future work.
- ARCH-03: UTC clock abstraction only initially. Inventory and validate existing timestamp semantics and hosting timezone; do not convert stored exam time during an active exam. Complete migration after staging and backup.
- PERF-03: audit remaining synchronous Drive calls across other workflows; avoid expanding scope before regression testing. Staging load harness now polls pending Drive jobs instead of treating queued responses as failures; local live ACL happy-path checks passed; staging load and the SEC-04A failure/effective-ACL postconditions remain pending. See `technical-audit-phase-1-deploy.md`.

## Status discipline

Move an item to VERIFIED only after build, relevant regression/integration tests, and operational checks as applicable. No production deployment or database migration is performed by creating a branch.
