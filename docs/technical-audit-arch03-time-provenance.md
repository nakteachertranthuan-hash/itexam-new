# ARCH03 UTC provenance inventory and future-writer pilot

Read-only source baseline 73337b10f9c89f47591c045fd7002fcaec8440db plus reviewed
planned 47 snapshot identity (11a5c663); no production timestamps examined.
No field is classified by its name alone. SQL datetime/datetime2 returns
DateTimeKind.Unspecified; neither stores a time-zone offset. An app's current
IIS local zone does not prove historical provenance. A blanket UTC conversion,
SET TIMEZONE/server-time change or reinterpretation by suffix is unsafe.
School year and date-calendar rules are separately business-calendar semantics.

## Timestamp inventory

| Field group | Source write/read contract | Decision |
| --- | --- | --- |
| ExamAttempts StartTime, ExpiresAt, SubmitTime; ExamAttemptAnswers UpdatedAt/ManualGradedAt; attempt TeacherGradedAt | ExamWorkflowService/ExamAnswerService obtain _clock.LegacyLocalNow; exact legacy compare in ExamExpiryPolicy; timeout SubmitTime uses cutoff, inclusive 30s grace | Preserve legacy time basis, SQL datetime precision and no grace changes. A future verified UTC shadow needs explicit provenance and single-sample dual write, not blanket historical fill. |
| StudentPractices EditExpiresAt, CreatedAt, ClosedOrSubmittedAt, GradedAt; StudentPracticeImages UploadedAt; ExamPracticeArtifacts DriveLockedAt, CapturedAt, CreatedAt, UpdatedAt | PracticeWorkspaceService, PracticeDriveQueue, ExamPracticeService/worker, DashboardService and raw copied legacy deadlines | Keep all existing CAS/comparison/event cutoffs. Queue close/finalize does not shift legacy. |
| PracticeDrawingUploadIntents ExpectedExpiresAt (45) | Raw datetime exact copy of persisted legacy exam/practice deadline for equality CAS; never UTC | Preserve raw value + open-generation comparisons; do not convert expected deadline. |
| PracticeDrawingUploadIntents CreatedAtUtc, AvailableAtUtc, LeaseUntilUtc, CompletedAtUtc, AppliedAtUtc (45) | SQL SYSUTCDATETIME for queue/lease; AppliedAtUtc sampled once at actual authorized local apply; legacy receipt fields/DTO derive same UTC instant.ToLocalTime | Explicit new UTC instant, datetime2; old receipt compatibility intact. |
| PracticeWriterIntentJournal (46 planned separately) | SQL SYSUTCDATETIME Created/Observed/Applied/Verified/Completed/Available/RecoveryLeaseUntilUtc; current expiry still fresh legacy local after authorization, no grace edit | No history conversion; verify exact branch before integrated chain. |
| ExamPracticeArtifact DriveVerifiedAtUtc, DriveVerifiedModifiedUtc, SubmittedViewerVerifiedAtUtc | UTC current verification and Google DateTimeOffset.UtcDateTime; publication independently verified | Explicit UTC instants but historical values verify provenance; view now uses host ToLocalTime, future display-only fix, not worker logic. |
| ExamPracticeCaptureJobs / PracticeDriveJobs AvailableAtUtc, LeaseUntilUtc, FailedAtUtc, CreatedAtUtc | App DateTime.UtcNow and SQL SYSUTCDATETIME queue schedules/leases; datetime2, SQL lease CAS | Explicit UTC scheduler; do not replace lease clock or compare to legacy cutoffs. |
| PracticeGradingGrant GrantedAtUtc, ExpiresAtUtc, RevocationRequestedAtUtc, RevokedAtUtc | PracticeGradingGrantService injected UTC clock and verified provider DateTimeOffset expiration; datetime2 | Explicit UTC; no grant/lease behavior changes. |
| ExamFocusEvents OccurredAtUtc | Client DateTimeOffset → UTC clamped against legacy StartTime.ToUniversalTime and current UTC boundary | Mixed provenance (client event and legacy-derived clamp); existing persisted values not converted. Result.cshtml displays raw UTC clock text with no zone label. Future provenance-aware display only. |
| QuestionIssueReports CreatedAtUtc/ResolvedAtUtc; ExamSchoolAssignment AppliedAtUtc; ExamAttempt VoidedAtUtc | Explicit app UTC writers (issue report/assignment audit/clock); some datetime2, verify precise SQL metadata before any new contract | Separate display/DTO pilot candidates, no retroactive label repair. |
| StudentWrongQuestionProgress LastWrongAtUtc, LastPracticedAtUtc | LastWrongAtUtc derived by ToUtcSafe from legacy submitted/start local clock (mixed provenance); LastPracticedAtUtc DateTime.UtcNow; planned47 ties mastery to exact snapshot answer ID and preserved counters | Keep legacy comparison and 47 exact identity; do not reinterpret LastWrongAtUtc or change mastery clocks. |
| StudentLessonNotes CreatedAtUtc, UpdatedAtUtc | Both columns introduced as datetime2, entity defaults and service write DateTime.UtcNow from inception; DB SQL round-trip loses Kind, no migration backfill/local writer found | Targeted no-schema UTC serialization/display pilot; explicitly stamp known note-column read as UTC at DTO mapper only. No history write or grade impact. |
| LessonInteractivePackage UploadedAtUtc, StudentLessonCheckpoint CorrectAtUtc | App DateTime.UtcNow (video/interactive package and checkpoint) | Explicit UTC, no sandbox or grade changes. |
| Lesson CreatedAt/UpdatedAt; StudentLesson StartedAt/LastAccessedAt/CompletedAt; StudentLessonQuizAttempts SubmittedAt | LessonService and InteractiveCheckpointService use DateTime.Now; entity defaults local | Legacy local educational workflow timestamps; candidate later additive shadow for new events only after review. |
| AppUser CreatedAt, UpdatedAt, UserLogin.LinkedAt, Organization/Class/Subject/TeacherAssignment CreatedAt/AssignedAt; StudentClassHistory EffectiveFrom/EffectiveTo/CreatedAt | AdminManage, account orchestration/profile, activation, rollover use DateTime.Now; historical school-year calendar | Preserve legacy and business calendar. No history backfill from current local zone. |
| AppUser ActiveSessionLastActivityAt, LastSeenAt and LoginTransferRequests CreatedAt/ExpiresAt/DecidedAt/NotifiedAt/TeacherHelpRequestedAt/TeacherHelpDeniedAt/CodeSentAt | LoginDeviceGuard callers use UTC now (despite no Utc suffix), session idle/touch SQL compare UTC; login alert server emits explicit Z from this contract | Sensitive auth TTL, preserve unchanged. Audit browser display fixed Vietnam time later; no renames/conversion. |
| UserSessionModel LastVerifiedAt and auth cookie issued local DateTime | SessionHelper/AuthVerificationService legacy DateTime.Now and 2-minute cache check | In-memory/cookie locality, not same as persisted UTC activity. No security policy edits. |
| PasswordResetTokens CreatedAtUtc/ExpiresAtUtc/VerifiedAtUtc/ResetSessionExpiresAtUtc/UsedAtUtc; LocalLoginThrottleBuckets, exam room code bucket ExpiresAtUtc | PasswordResetService UTC, SQL SYSUTCDATETIME for throttles | Explicit UTC and security sensitive; no expiry/security changes. |
| Google provider revision/modified UTC; R2 expiry/metadata | DateTimeOffset.UtcDateTime, UTC DateTime + explicit provider expiry | Do not use raw local conversion to decide historical correctness; preserve existing Drive verification cutoff behavior. |
| Export filenames and school-year label | DateTime.Now, display/business dates | Not persisted UTC instants; prefer explicit Vietnam business zone only in separate reviewed display change. |

## Concrete note-wire problem

MVC JsonResult uses JavaScriptSerializer. A SQL datetime2 read returns
Kind.Unspecified. Serializing it as DateTime implicitly calls ToUniversalTime,
which assumes IIS host-local time. If the stored value is actually UTC and
the host is UTC+07, this shifts the serialized epoch by seven hours; on a
UTC runner it accidentally looks right. The old note client also uses
toLocaleString('vi-VN') without an explicit timeZone, so client location
changes displayed wall time. Neither is evidence of stored data corruption.

Smallest pilot: only note service future writes via IClock + verified UTC
guard; known UTC column DTO timestamps receive explicit provenance at the
mapping boundary (no stored data rewrite), expose ISO-8601 Z fields while
keeping legacy MVC date fields correctly UTC-tagged, and shared client
formatter uses Asia/Ho_Chi_Minh. Preserve note ownership, title/content,
counts/order, old API epoch names and all exam/worker/session deadlines.
Other UTC render issues stay inventory: Drive host-local display, focus
UTC without label, login-alert browser local time. No schema/migration ID.

Validation: isolated private SQL actual datetime2 roundtrip and MVC JsonResult
wire; explicit alternate host-zone arithmetic demonstrates possible shift;
native Chromium controlled timezone overrides and Node multi-zone comparison
use only deterministic synthetic ISO/epoch values. No production DB, hosting,
real student history, or process/user timezone modifications.
