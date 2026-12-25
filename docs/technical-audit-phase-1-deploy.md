# Technical audit phase 1 — staging acceptance

**Do not deploy or merge without a successful Windows build and staging validation.** This branch combines changes to the exam data model, result visibility, answer concurrency, Drive queue, and initial modularization. No production DB is modified by this branch.

## Status

- BUILD-01: single Newtonsoft.Json 13.0.4 reference; restore/build still required.
- EXAM-03: one setting per exam, false for new exams, true for legacy exams at migration; permission checks include student result and receipt, catalog, dashboard history/average, wrong-answer review/check and practice artifact access. Previously disclosed answers cannot be retracted.
- EXAM-02: bigint revision per answer, optimistic compare-and-set with exact retry, same attempt lock, versioned final answers. Flag changes do not increase revision. Stale versions are not auto-overwritten. Browser draft conflict requires review or explicit use of server answers; timeout uses committed server answers for conflicts.
- PERF-03: selected reopen flows moved to the existing durable SQL queue, new job kinds 5/6. Remaining Drive-in-transaction flows (e.g. draw.io upload and ordinary close/grade) are deferred. Lease loss during a remote action requires further work.
- WORKER-01: source-level SQL queue recovery reviewed; actual IIS/Plesk configuration and recycle tests are pending.
- ARCH-01: extract ExamAnswerService, ExamExpiryPolicy, TeacherDashboardExpirySweep; keep ExamWorkflowService facade and shared context. Remaining large services/other responsibilities deferred.
- ARCH-03: injectable UTC clock for exam workflow, explicitly preserves legacy local time. No stored timestamp conversion; requires timezone provenance and maintenance window.

## Migration / EF6 gate

Migration: `202612250000000_AddExamResultPolicyAndAnswerRevision`.
Adds `dbo.Exams.AllowStudentViewResult bit NOT NULL DEFAULT 0`, sets pre-existing exams to true, adds `dbo.ExamAttemptAnswers.AnswerRevision bigint NOT NULL DEFAULT 0`. New job enum values do not create columns.

The EF6 resource snapshot is adapted from the last migration (rather than scaffolded by an installed EF6 runtime); XML structure and only the intended added CSDL/SSDL/mapping/enum nodes were independently verified. Confirm by scaffolding a temporary comparison migration in Visual Studio on a disposable branch/database; no additional model schema changes should be found. Remove that temporary comparison migration after inspection. Generate and review migration SQL via Package Manager Console `Update-Database -Script`. Test Up and Down on a disposable database. Never run this against production until verified.

Schedule deploy outside exams: prevent new exam starts, confirm no active attempts or relevant Drive jobs, back up SQL, deploy matching app and migration together. Existing pages without revisions must be reloaded; mixed legacy/new writers are not supported. Preserve hosted secrets/configuration. Rollback must account for new rows/jobs and removed visibility/revision columns; do not blindly downgrade to a build that could reveal withheld results.

## Windows build and tests

- `nuget restore itexam-v2.sln`
- `MSBuild itexam-v2.sln /p:Configuration=Release /p:MvcBuildViews=true`
- `itexam-v2.Tests\bin\Release\itexam-v2.Tests.exe --noresult`
- Run SQL integration tests on a fresh disposable local SQL Server database only. See test-specific environment variable guards (`ITEXAM_ATTEMPT_TEST_SQL`, Drive queue test configuration). Verify migration/metadata before running.
- Test account roles, same-school and cross-school access, hidden results in HTML/JSON, teacher toggling/copy, wrong question endpoints and direct artifacts.
- Concurrent saves, duplicate retry/lost ACK, two tabs, stale final submit, manual vs timeout submit, reconnect and local draft conflict.
- Queue: reopen during submit/expiry, Drive failure/429 and retry, pending lease, permissions revoked and role/scope changed, recycle recovery, no duplicate grants/capture, no exposure of edit link after expiry. See `practice-drive-queue-deploy.md`.
- Load test 30/100/150 concurrent students (staging only); measure p95 autosave < 1s, submit < 3s, no acknowledged answer lost, no duplicate active attempt. Do not treat targets as measured results.
- Review `technical-debt-log.md` and `exam-time-migration-plan.md`.

## Evidence available before PR

Source merge and project XML checks; migration snapshot structural comparison; agent JavaScript parse checks for exam script and loadtest. Windows/MSBuild, Razor compilation, NUnit execution, migration Up/Down, SQL concurrency, live Drive, load and IIS tests unavailable in this environment. These are acceptance gates, not passing tests.
