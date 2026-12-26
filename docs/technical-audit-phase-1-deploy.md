# Technical audit phase 1 — staging acceptance

**Do not deploy or merge without a successful Windows build and staging validation.** This branch combines changes to the exam data model, result visibility, answer concurrency, Drive queue, and initial modularization. No production DB is modified by this branch.

## Status

- BUILD-01: single Newtonsoft.Json 13.0.4 reference; Windows restore, Release MSBuild and Razor compilation verified at baseline `092ad09`.
- EXAM-03: one setting per exam, false for new exams, true for legacy exams at migration; permission checks include student result and receipt, catalog, dashboard history/average, wrong-answer review/check and practice artifact access. Previously disclosed answers cannot be retracted.
- EXAM-02: bigint revision per answer, optimistic compare-and-set with exact retry, same attempt lock, versioned final answers. Flag changes do not increase revision. Stale versions are not auto-overwritten. Browser draft conflict requires review or explicit use of server answers; timeout uses committed server answers for conflicts.
- PERF-03: selected reopen flows moved to the existing durable SQL queue, new job kinds 5/6. Remaining Drive-in-transaction flows (e.g. draw.io upload and ordinary close/grade) are deferred. Lease loss during a remote action requires further work.
- WORKER-01: source-level SQL queue recovery reviewed; actual IIS/Plesk configuration and recycle tests are pending.
- ARCH-01: extract ExamAnswerService, ExamExpiryPolicy, TeacherDashboardExpirySweep; keep ExamWorkflowService facade and shared context. Remaining large services/other responsibilities deferred.
- ARCH-03: injectable UTC clock for exam workflow, explicitly preserves legacy local time. No stored timestamp conversion; requires timezone provenance and maintenance window.

## Migration / EF6 gate

Migration: `202612250000000_AddExamResultPolicyAndAnswerRevision`.
Adds `dbo.Exams.AllowStudentViewResult bit NOT NULL DEFAULT 0`, sets pre-existing exams to true, adds `dbo.ExamAttemptAnswers.AnswerRevision bigint NOT NULL DEFAULT 0`. New job enum values do not create columns.

The EF6 resource snapshot was adapted from the last migration rather than scaffolded initially. Windows CI run #4 subsequently verified EF model/history compatibility, no pending migrations and migration Up/Down on an isolated LocalDB. The follow-up test adds a populated legacy answer fixture and verifies the actual SQL default for a new exam; re-run Windows CI at the follow-up head. Generate and review SQL via Package Manager Console on a disposable development checkout: `Update-Database -Script -SourceMigration 202612240243030_AddExamFocusMonitoring -TargetMigration 202612250000000_AddExamResultPolicyAndAnswerRevision`. Rehearse Up → Down → Up on an isolated target-version SQL Server using representative synthetic rows. Do not run migration against production.

Schedule deploy outside exams: prevent new exam starts, confirm no active attempts or relevant Drive jobs, back up SQL, deploy matching app and migration together. Existing pages without revisions must be reloaded; mixed legacy/new writers are not supported. Preserve hosted secrets/configuration. Rollback must account for new rows/jobs and removed visibility/revision columns; do not blindly downgrade to a build that could reveal withheld results.

## Windows build and tests

- `nuget restore itexam-v2.sln`
- `MSBuild itexam-v2.sln /p:Configuration=Release /p:MvcBuildViews=true`
- `itexam-v2.Tests\bin\Release\itexam-v2.Tests.exe --result=TestResult.xml --labels=On`
- Windows CI configures private `ITExam_CI` LocalDB and six isolated test DB connection variables; its bounded startup retries require a real SQL connection/version query before NUnit (CLI exit code alone is not enough); see `.github/workflows/technical-audit-windows.yml`. The migration test explicitly requires that private LocalDB; do not point it at target SQL or hosting. Inspect result XML and require all mandatory SQL tests passed, zero failures, skips and inconclusives. Target SQL validation is a separate rehearsal.
- Test account roles, same-school and cross-school access, hidden results in HTML/JSON, teacher toggling/copy, wrong question endpoints and direct artifacts.
- Concurrent saves, duplicate retry/lost ACK, two tabs, stale final submit, manual vs timeout submit, reconnect and local draft conflict.
- Queue: reopen during submit/expiry, Drive failure/429 and retry, pending lease, permissions revoked and role/scope changed, recycle recovery, no duplicate grants/capture, no new editing capability after expiry and no effective public/non-owner writer after confirmed lock; a previously known Drive link can remain readable by product decision. See `practice-drive-queue-deploy.md`.
- Load test 30/100/150 concurrent students (staging only); measure p95 autosave < 1s, submit < 3s, no acknowledged answer lost, no duplicate active attempt. Do not treat targets as measured results.
- Review `technical-debt-log.md` and `exam-time-migration-plan.md`.

## Verified baseline (25 December 2026)

- Commit `092ad09aa3c52902183d983d8bc19b06a3068e38`, [Windows run #4](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51797784395), Windows Server 2022, SQL Server LocalDB 15.0.4382.1. NuGet restore, Release MSBuild/Razor and regression passed; NUnit **1001 passed, 0 failed, 0 skipped**, seven mandatory SQL integration tests passed. [NUnit artifact](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51797784395/artifacts/17852847993) (7-day retention).
- LocalDB migration Up/Down, model compatibility, no pending migrations, concurrent attempt/save writes and simulated Drive queue: PASS at this baseline. This is not a target SQL Server, Google Drive, IIS/Plesk or end-to-end load-test result.
- Follow-up work strengthens migration assertions and fixes both loadtest Drive readiness paths; offline harness tests, syntax check and reconciliation unit tests are part of Windows CI for the new head. Consult the latest CI run for its outcome; do not attribute baseline CI evidence to later commits.

## Remaining staging gates (record partial evidence; do not infer full PASS)

### Prerequisites and safety gate

- Confirm separate Windows IIS/Plesk staging slot, HTTPS DNS, target-version/edition SQL Server with isolated database/login and protected configuration, and separate QA Google project/service account/owner/template. Verify no production connection string, session DB, credentials, Drive folder, DNS/proxy or shared worker. Keep staging network isolated from production SQL. Do not copy real student data for load fixtures. Anyone-with-link is an intentional product sharing policy, not restricted identity access or a privacy boundary; keep all QA files synthetic and revoke test grants after use. Revision history does not replace permission enforcement.
- Choose a synthetic schema/representative data rehearsal; if later authorized to use a production-derived database, restore only into isolated staging and sanitize identifiable/credential data. Record exact staging commit, SQL version, DB compatibility level, IIS settings, UTC clock and app version, not credentials or real records.
- Record result, timestamp, operator, commit, fixture IDs and evidence link per row. Stop after a failed gate; fix and repeat with a fresh isolated fixture. Never run load or recycle tests on a production host.

| Gate | Status | Required evidence / pass criteria |
|---|---|---|
| S1 Target SQL migration | NOT RUN | Reviewed migration SQL; pre-migration representative synthetic exam and answer rows, baseline counts/checksum; Up adds two intended fields, old exams true/new default false, pre-existing answer revision 0/content unchanged; EF model compatibility; no pending migration; Down and re-Up retain pre-existing payloads. Rehearse restore from staging backup. |
| S2 Exam correctness | NOT RUN | Same/cross-school access; hidden score/answer in submit receipt, result, catalog/history/dashboard, wrong-question review and direct artifact link disclosure by ITExam (known external Drive URLs remain governed by the Drive ACL per SEC-04); teacher toggling and copy. Two tabs, stale CAS, exact retry/lost ACK, manual vs timeout submit, reconnect. No acknowledged answer lost. |
| S3 Live Google Drive QA | PARTIAL — local live Docs lifecycle PASS; full staging/failure checks pending | Create/open/reopen both practice and exam files, pending→ready, slow/failed requests, 429/retry, re-open concurrent with submit/expiry, file permissions revoked/identity change. Check remote state against SQL jobs/artifacts; no extra files or new editing access after closure. Product decision SEC-04: non-discoverable anyone-writer only while editing; pause/expiry revokes the writer; after confirmed submission/lock, the same known link can be non-discoverable anyone-reader. Verify effective ACL including inherited grants and owner-restricted content lock, reconcile publication failure separately from capture (SEC-04A). See PR #163 for observed local evidence, not a full staging PASS. |
| S4 IIS/Plesk recycle recovery | NOT RUN | Verify actual staging start mode/preload/idle timeout, fixed machineKey and SQL session isolation. Force controlled app-pool recycle only in staging, with pending/claimed Drive job and active synthetic exam. Job persists/reclaims after 120s lease; one file, no lost ACK, session/antiforgery continuity, closed files not editable even by a previously authorized link holder; non-discoverable reader may remain after submission. Record queue transitions and times. See `practice-drive-queue-deploy.md`. |
| S5 Load 30 → 100 → 150 | NOT RUN | Separate new fixture per run using `loadtest/README.md`; collect k6 summary/exit code, server metrics and SQL reconciliation output. Each exam run: p95 autosave <1 s, ordinary submit <3 s, every synthetic student's receipt and latest ACK content/revision matches SQL, no duplicate attempts. Live Drive modes separately observe workspace-ready/p95 and permission/file integrity; measure actual browser editor readiness separately. |
| S6 UTC provenance | NOT RUN | Inventory writers and stored timestamp types/time zones; historical corroboration and source timezone verified before designing conversion. No conversion in this PR; see `exam-time-migration-plan.md`. |

**Release hold:** no production deployment, merge, migration, credential rotation or UTC conversion is authorized by a green CI alone. Reconcile all applicable staging results and obtain the release decision. A rollback that removes result-policy columns can expose results, so do not downgrade blindly.
