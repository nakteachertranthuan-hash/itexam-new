# UTC migration plan — ARCH-03 (decision 26 December 2026)
 
## Accepted product decision; implementation is still pending
 
- Business display timezone: Vietnam, IANA `Asia/Ho_Chi_Minh` (normally UTC+07:00 today; Windows equivalent `SE Asia Standard Time` where available and verified). Store future **instant** timestamps in UTC after a reviewed, coordinated migration; use explicit offset/Z at boundaries. Calendar dates, school-year labels and durations are not instants.
- Preserve old unverified timestamps exactly as recorded. Label them as legacy/unknown timezone when relevant; do not silently reinterpret or shift old values. Neither a column name nor SQL/Windows current UTC offset is historical proof.
- This phase introduces `IClock.UtcNow` and `LegacyLocalNow()`, not timestamp conversion. Existing application writers and deadline calculations intentionally remain mixed UTC/server-local until a new migration is approved. This document and the read-only inventory tool change no runtime, schema, production data or existing timestamps.

## Source-based writer classification
 
Observed at phase-1 source baseline `43ec510`. These are writer hypotheses based on source, migrations and model, not a claim that every historical deployment used the same OS/SQL timezone. Inventory all additional writers, import/seed scripts, direct SQL, JSON, jobs, grading and reports for each deployed version.
 
| Class | Fields / writers observed | Treatment |
|---|---|---|
| Legacy IIS/Windows local exam instants | `Exams.CreatedAt`, `Questions.CreatedAt/UpdatedAt`; `ExamAttempts.StartTime/ExpiresAt/SubmitTime/TeacherGradedAt`; `ExamAttemptAnswers.UpdatedAt/ManualGradedAt`. `ExamWorkflowService`, answer CAS, teacher management use `DateTime.Now` or `IClock.LegacyLocalNow()`. | Preserve raw values. Validate each writer's actual host zone and deployment period before interpreting historical records. |
| Legacy IIS/Windows local Drive/practice instants | `ExamPracticeArtifacts.CreatedAt/UpdatedAt/CapturedAt/DriveLockedAt/DriveVerificationCutoff`, `StudentPractices.CreatedAt/EditExpiresAt/ClosedOrSubmittedAt/GradedAt`, `PracticeTopics.CreatedAt`, `PracticeDriveFolders.CreatedAt`, `StudentPracticeImages.UploadedAt`. `ExamPracticeService`, practice workspace, queue/outbox/capture worker mix local business deadlines with UTC job leases. | Separate local and UTC fields. Conversion of one side alone can change expiry or Drive verification and late-edit behavior. |
| Already UTC exam/Drive instants | `ExamAttempts.VoidedAtUtc`, `ExamFocusEvents.OccurredAtUtc` (browser offset/Z normalized and clamped), `ExamPracticeArtifacts.DriveVerifiedAtUtc/DriveVerifiedModifiedUtc`, `ExamSchoolAssignments.AppliedAtUtc`, question-issue/wrong-question UTC fields. | Do not convert again. Some UTC columns are SQL `datetime`, not `datetime2`. Focus normalization currently derives a UTC bound from legacy attempt start using the executing host zone, so do not use it as independent historical timezone proof. |
| Already UTC jobs and auth | `PracticeDriveJobs.AvailableAtUtc/LeaseUntilUtc/FailedAtUtc/CreatedAtUtc`, `ExamPracticeCaptureJobs.AvailableAtUtc/LeaseUntilUtc/FailedAtUtc`, practice grading-grant UTC fields, password-reset UTC fields. `LoginDeviceGuardService` also uses UTC for `Users.ActiveSessionLastActivityAt/LastSeenAt` and `LoginTransferRequests.CreatedAt/ExpiresAt/DecidedAt/NotifiedAt/TeacherHelpRequestedAt/TeacherHelpDeniedAt/CodeSentAt` despite missing UTC suffix. | Preserve UTC semantics. Queue SQL `SYSUTCDATETIME()` and app `DateTime.UtcNow` must use consistent synchronized clocks. Verify all historical writers; names alone are not authoritative. |
| Legacy local organization / learning | `Users.CreatedAt/UpdatedAt`, `UserLogins.LinkedAt`, school/class/subject/assignment and student class history instants; lessons and student lesson/quiz timestamps such as `CreatedAt/UpdatedAt/StartedAt/LastAccessedAt/CompletedAt/SubmittedAt`. App/default constructors and seed use `DateTime.Now`. Some learning fields (interactive package `UploadedAtUtc`, checkpoint `CorrectAtUtc`, notes UTC fields) are already UTC. | Inventory separately; no blanket update based on column names or table. SQL session provider infrastructure has its own UTC/local lock fields; do not migrate it as business data. |
| SQL Server-local writers | Migrations `202611200403091_AddSubjectAndTeacherClassScope` and `202611260205000_AddStudentClassHistoryAndClassSnapshots` use SQL `GETDATE()` (the latter also copies an existing user CreatedAt). Review SQL defaults, direct import/fixture scripts and load seed. | SQL host and IIS host may have different offsets. Verify writer/version/host, not just one clock. |
| Calendar / duration | `SchoolYear`, business calendar dates, `DurationMinutes`, focus event `DurationSeconds`, elapsed/remaining seconds and configured grace. | Keep calendar meaning in Vietnam time and durations as numeric intervals; never timezone-shift these. |
| Unknown / mixed historical writers | Imported data, historical hosts/timezone changes, copied records, unknown migration/seed versions or inconsistent evidence. | Explicitly classify as unknown. Retain original values, no assumed offset. Do not infer a person's identity or timezone from stored clock text. |
 
The initial migration uses SQL `datetime` for unzoned exam timestamps; later migrations also use `datetime` for already-UTC `VoidedAtUtc`, Drive verification and password-reset timestamps. Focus/worker leases use `datetime2`. The datatype itself does not establish timezone.
 
## Guarded read-only inventory — isolated QA/synthetic only
 
[`tools/qa-utc-provenance-readonly.sql`](../tools/qa-utc-provenance-readonly.sql) emits the current SQL offset, temporal column metadata/default expressions, and fixed aggregate-only anomaly candidates for the 42-migration phase-1 exam/Drive schema. It emits no row IDs, student records, answer payloads, credentials, catalog/principal names or individual historical timestamps. The caller supplies an independently verified expected **database catalog and database principal**, plus explicit QA/synthetic purpose; the batch checks them with binary comparison and byte length, rejects system catalogs and unexpected history/schema, and never substitutes values into SQL object names. No dynamic SQL, writes, production/host connection or automatic migration.
 
The label/name check cannot establish isolation by itself. Before use, verify the authorized target's scope, purpose, protected connection and fixture. Use a dedicated, separately authorized **open scoped connection** on an isolated QA database or a fresh synthetic SQL instance, not a live application connection; never point it at production or a shared database. Do not place credentials in a command line, repository, report or public diagnostic endpoint. Native SQL parameter binding is required; do not use sqlcmd `-v` string substitution or paste caller input into SQL. Dispose the dedicated connection after the inventory; the batch's lock timeout/deadlock priority settings are connection-local.
 
Example, PowerShell 5.1 or newer, using an already-open System.Data.SqlClient connection from the approved secure local harness (not supplied by this runbook):
 
```powershell
function Read-QaUtcProvenance {
    param(
        [Parameter(Mandatory)][System.Data.SqlClient.SqlConnection]$Connection,
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$ExpectedCatalog,
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$ExpectedPrincipal,
        [Parameter(Mandatory)][ValidateSet('QA','SYNTHETIC')][string]$EnvironmentKind,
        [Parameter(Mandatory)][string]$ReviewedSqlFile
    )
    if ($Connection.State -ne [System.Data.ConnectionState]::Open -or
        $ExpectedCatalog.Length -gt 128 -or $ExpectedPrincipal.Length -gt 128 -or
        $Connection.Database -cne $ExpectedCatalog) {
        throw 'Expected a verified open QA/synthetic connection and exact catalog.'
    }
    $command = $Connection.CreateCommand()
    try {
        $command.CommandText = Get-Content -LiteralPath $ReviewedSqlFile -Raw
        $command.CommandTimeout = 30
        $command.Parameters.Add('@ExpectedCatalog',[System.Data.SqlDbType]::NVarChar,128).Value = $ExpectedCatalog
        $command.Parameters.Add('@ExpectedPrincipal',[System.Data.SqlDbType]::NVarChar,128).Value = $ExpectedPrincipal
        $command.Parameters.Add('@EnvironmentKind',[System.Data.SqlDbType]::NVarChar,16).Value = $EnvironmentKind
        $adapter = [System.Data.SqlClient.SqlDataAdapter]::new($command)
        try {
            $result = [System.Data.DataSet]::new()
            [void]$adapter.Fill($result)
            return ,$result
        } finally { $adapter.Dispose() }
    } finally { $command.Dispose() }
}
# $verifiedConnection, $expectedCatalog, $expectedPrincipal are supplied from
# independently checked QA-only context, never copied from a production config.
# $report = Read-QaUtcProvenance -Connection $verifiedConnection -ExpectedCatalog $expectedCatalog -ExpectedPrincipal $expectedPrincipal -EnvironmentKind QA -ReviewedSqlFile '<reviewed repository checkout>/tools/qa-utc-provenance-readonly.sql'
# $report.Tables | ForEach-Object { $_ | Format-Table -AutoSize }
```
 
Keep output in an appropriate private QA evidence record. Query guards stop on an unexpected catalog/principal/schema or insufficient permissions; do not grant broad privileges to obtain an inventory. SQL2016-compatible aggregate/metadata queries were previously exercised in the authorized scoped QA probe (current SQL offset +420 minutes; 2 attempts, 6 answers, 1 practice, zero focus/artifact/queue rows; one submit-beyond-grace candidate, other checked ordering candidates zero). That is evidence of current QA clock and probe structure, **not** confirmation of historic timezone; this generalized parameterized tool additionally requires review/validation of guards on an isolated test before routine use. Nonzero candidates prompt investigation, not an automatic correction: timeout, retry/backoff, manual grading and legacy data can produce expected differences. An empty UTC table in QA proves no historical writer provenance.
 
## Evidence needed for historical source classification
 
1. On actual approved SQL host, record `SYSDATETIMEOFFSET()`, `SYSUTCDATETIME()`, timezone offset, metadata and SQL version from the inventory. On actual IIS host, obtain provider-supported read-only timezone ID/offset and current UTC/local clocks (e.g. provider runs `tzutil /g`, `[TimeZoneInfo]::Local.Id`, `[DateTimeOffset]::Now.ToString('o')`, `[DateTime]::UtcNow.ToString('o')`). A browser or operator PC timezone is not the IIS host timezone; SQL host may be separate.
2. Map past deployment periods, host moves, SQL migrations/imports and timezone setting changes. Current clock offset is evidence for current settings only, not a historical source offset. Do not assume even a nominal Vietnam deployment always used Vietnam time.
3. Where independently authorized, compare a few known event instants across trusted records (e.g. timestamped IIS UTC log plus matching known exam event, operator-recorded time with offset, independently recorded Drive UTC event), using the exact writer/version and expected latency. Current stored UTC focus events can be clamped against a host-converted legacy start; that makes them consistency evidence, not independent proof. No broad production row access or user/student records needed for the current QA design.
4. Record per field and deployment period: writer callsite/SQL default, storage type, intended basis (UTC, IIS-local, SQL-local, calendar, unknown), evidence source, confidence, and any conflicting writers. Leave unknown history raw and marked unknown. If the owner/provider cannot establish past timezone, no more user action is required to preserve the history; do not guess.
 
## Proposed additive migration and acceptance gates (NOT implemented)
 
1. Design a separate migration for new instant columns with unambiguous UTC names and `datetime2` or `datetimeoffset` where original offsets are needed. Do not overwrite legacy values or double-convert already-UTC values. Keep a source-zone/provenance classification or nullable counterpart; unverified old data has no inferred UTC. Review database/default writers as well as app writers. No runtime/schema change is part of this documentation.
2. On isolated synthetic/representative authorized staging, validate conversion for proven periods using historical zone rules (including DST ambiguous/nonexistent times in source zones where applicable; Vietnam display policy is distinct). Do not blindly subtract seven hours from every datetime. Preserve historical raw values and compare all before/after rows.
3. Switch new writes, deadline comparisons, manual/timeout/focus/Drive cutoff, leases and serialization coherently to UTC, with explicit offset/Z at boundaries. EF6 `DateTimeKind.Unspecified` is not evidence of local time: use deliberate UTC interpretation only for proven UTC columns. Convert to Vietnam time for display/report/calendar semantics; preserve unknown legacy display rather than label it as converted.
4. Test fixed-clock exact expiry, 30s grace, manual vs timeout, reconnect and two-tab CAS, UTC/legacy coexistence, host timezone differences, DST ambiguity, focus clamping, Drive remote modified UTC/owner restriction, leases/heartbeat, JSON/browser countdown and PDF/export/report formatting, UTC fields unchanged, unknown/raw values unchanged, timed load and rollback with matching app/schema.
5. Release gate: no active attempts/practice/Drive work; separately approved maintenance window, verified scoped backup and restore rehearsal, exact build/artifact hashes, deploy matching schema and app together, no mixed-version writers, verify time/display/deadline behavior before reopening. Do not convert production or merge from a green test alone. Record what remains unknown and any explicit release risk decisions.
 
**Status:** S6 inventory is partially evidenced on isolated QA; historical provenance is not proven and conversion is NOT RUN. This is a separate proposal from the current PR; no production timestamp update is authorized by this document.
