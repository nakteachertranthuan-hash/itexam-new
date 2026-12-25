# UTC migration plan — ARCH-03

This phase introduces a UTC time source and extracts examination expiry rules, not a data conversion. Existing workflow local timestamps remain local explicitly to avoid changing current deadlines.

## Inventory and validation

1. Inspect SQL catalog data types and defaults (including `datetime` vs `datetime2`), hosting TimeZoneInfo.Local, historical deployments, and time zone of stored legacy data.
2. Known exam fields to classify: Exam.CreatedAt, Question.CreatedAt/UpdatedAt, ExamAttempt.StartTime/ExpiresAt/SubmitTime/TeacherGradedAt, ExamAttemptAnswer.UpdatedAt/ManualGradedAt, ExamPracticeArtifact.CreatedAt/UpdatedAt/CapturedAt/DriveLockedAt/DriveVerificationCutoff. Verify every writer, including direct SQL, JS payloads, grading, reporting, and background jobs. UTC fields (VoidedAtUtc, focus events, worker AvailableAtUtc/LeaseUntilUtc, DriveVerifiedAtUtc, school assignment, wrong-question progress) must not be converted again.
3. Inventory practice and authentication times independently; classify date-only and duration values separately.
4. Establish the actual source timezone with production metadata and known historical examples. Do not assume the local host uses Vietnam time.
5. On staging, generate and review explicit conversion SQL for only verified local timestamps and datetime2 schema changes, including nullable fields. Confirm timezone offsets under historic rules where applicable, and compare row samples and countdowns.
6. Maintenance window: stop new exams, confirm no Doing attempts or active practice/Drive operations, backup, rehearse rollback, deploy schema and matching application together, validate then reopen. Avoid mixed-version writers.
7. Convert service calculations and boundaries to UTC and serialize with an explicit offset/Z; convert to Vietnam time only for display where intended. Check JavaScript countdown, PDF/export, reporting, timezone handling of EF DateTimeKind.Unspecified, and expiry sweeps.
8. Tests: exact expiry, 30s network grace, focus event ranges, background leases, historical result time, UTC/local formatting, no double-conversion, migration rollback and staging load.

Do not run any production timestamp update from this document. The actual conversion is blocked pending verified production time provenance.
