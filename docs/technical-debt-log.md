# Technical debt log — ITExam

Audit baseline: master `070a31a093cdec4a0eb1e8b2e9e9d31c17ab25d3` (25 December 2026).
Phase branch: `refactor/technical-audit-phase-1`. This log tracks work intentionally deferred, not fixed findings. Critical and high items should not be interpreted as accepted indefinite risk.

| ID | Severity | Status | Follow-up |
|---|---|---|---|
| SEC-07 | P0 conditional | VERIFY URGENTLY | Confirm all previously committed credentials and machineKey were rotated; never log secrets. Plan rotation outside exams. |
| SEC-01 | P1 | DEFERRED | Server-side HTML sanitization/context encoding, preserve interactive lesson sandbox. |
| SEC-02 | P1 | DEFERRED | Replace state-changing GET with anti-forgery POST. |
| SEC-03 | P1 | DEFERRED | POST access codes and rate-limit attempts; avoid URL leakage. |
| SEC-04 | P1 | DEFERRED | Strict named Drive permissions for exam policy, evaluate unlinked accounts. |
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

## Phase 1 follow-up

- WORKER-01: Verify deployed IIS start mode, preload, idle timeout, SQL session, and recycle recovery; code-level durability does not imply uninterrupted execution. Dedicated worker only if operational checks fail. Live Google Drive/IIS remains NOT RUN; LocalDB queue/fake Drive SQL integration passed in run #4.
- ARCH-01: Extract focused services incrementally; retain facade, test transaction boundaries before moving grading/submission. Large Drive/teacher/practice services remain future work.
- ARCH-03: UTC clock abstraction only initially. Inventory and validate existing timestamp semantics and hosting timezone; do not convert stored exam time during an active exam. Complete migration after staging and backup.
- PERF-03: audit remaining synchronous Drive calls across other workflows; avoid expanding scope before regression testing. Staging load harness now polls pending Drive jobs instead of treating queued responses as failures; actual staging load and permissions checks remain pending. See `technical-audit-phase-1-deploy.md`.

## Status discipline

Move an item to VERIFIED only after build, relevant regression/integration tests, and operational checks as applicable. No production deployment or database migration is performed by creating a branch.
