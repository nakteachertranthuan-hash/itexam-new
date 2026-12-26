using System;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;

namespace itexam_v2.Services.Practices
{
    // Public only because the provider implements this seam. Recovery resolves an exact
    // owner-scoped file, then SQL checks references before containment. Never delete a file.
    public interface IPracticeWriterRecoveryStorage
    {
        Task<string> ResolveWriterIntentFileAsync(string requestKey, string knownFileId, WorkspaceAppType appType, CancellationToken token);
        Task<bool> ContainWriterIntentAsync(string requestKey, string fileId, WorkspaceAppType appType,
            string knownPermissionId, string studentEmailHash, bool preserveSubmittedReader, CancellationToken token);
    }

    internal sealed class WriterWindowClosedException : InvalidOperationException
    {
        internal WriterWindowClosedException() : base("Đã hết thời gian mở quyền chỉnh sửa bài thi.") { }
    }

    // Scope only an exam writer sequence, not closure/readers/cleanup. DriveRetry invokes
    // this gate before EACH actual enabling request including quota backoff retries.
    internal sealed class PracticeWriterGrantWindow : IDisposable
    {
        private static readonly AsyncLocal<PracticeWriterGrantWindow> Ambient = new AsyncLocal<PracticeWriterGrantWindow>();
        private readonly PracticeWriterGrantWindow previous;
        private readonly Func<CancellationToken, Task<bool>> allowed;

        internal PracticeWriterGrantWindow(Func<CancellationToken, Task<bool>> allowed)
        {
            this.allowed = allowed;
            previous = Ambient.Value;
            Ambient.Value = this;
        }

        internal static async Task CheckAsync(CancellationToken token)
        {
            var current = Ambient.Value;
            if (current != null && !await current.allowed(token))
                throw new WriterWindowClosedException();
        }

        public void Dispose() { Ambient.Value = previous; }
    }

    internal sealed class WriterRecoveryPendingException : Exception
    {
        internal WriterRecoveryPendingException() : base("Quyền chỉnh sửa đang chờ xác minh; hãy thử lại sau.") { }
    }

    internal static class PracticeWriterIntentJournal
    {
        internal const byte PracticeKind = 1, ExamKind = 2;
        internal const int MaxUnresolved = 4096, MaxRows = 20000, LeaseSeconds = 120;
        private const int RescanSeconds = 300;

        internal sealed class Intent
        {
            public Guid GenerationId { get; set; }
            public int JobId { get; set; }
            public byte TargetKind { get; set; }
            public int TargetId { get; set; }
            public int StudentId { get; set; }
            public int SchoolId { get; set; }
            public int AppType { get; set; }
            public string RequestKey { get; set; }
            public string ExpectedFileId { get; set; }
            public string ExpectedPermissionId { get; set; }
            public string StudentEmailHash { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public string ObservedFileId { get; set; }
            public string ObservedPermissionId { get; set; }
            public DateTime? ObservedAtUtc { get; set; }
            public DateTime? AppliedAtUtc { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public DateTime? VerifiedAtUtc { get; set; }
            public DateTime? AvailableAtUtc { get; set; }
            public Guid? RecoveryLeaseToken { get; set; }
            public DateTime? RecoveryLeaseUntilUtc { get; set; }
            public bool RecoveryUncertain { get; set; }
            public bool RearmPending { get; set; }
            public int Attempts { get; set; }
            public string ErrorCode { get; set; }
        }

        private static SqlParameter Arg(string name, object value) => new SqlParameter(name, value ?? DBNull.Value);
        internal static string IdentityHash(string email) => string.IsNullOrWhiteSpace(email) ? null :
            PracticeDrawingUploadOutbox.Digest(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));

        internal static async Task<bool> BeginAsync(PracticeDriveQueue.Claim claim, Guid generation, int studentId,
            int schoolId, WorkspaceAppType appType, string requestKey, string expectedFileId, string expectedPermissionId,
            CancellationToken stopping, string preexistingCreateFileId = null, Guid? expectedPracticeOpenGeneration = null)
        {
            QaIsolation.ThrowIfEnabled();
            byte kind = claim.JobKind == PracticeDriveJobKind.CreateExamFile || claim.JobKind == PracticeDriveJobKind.ReopenExamFile
                ? ExamKind : PracticeKind;
            bool create = !string.IsNullOrWhiteSpace(requestKey);
            using (var db = PracticeDriveQueue.OpenDb())
            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                // Take the business lock before rechecking scope. Do not keep it across Drive.
                if (kind == PracticeKind)
                {
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, claim.TargetId);
                    var current = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
                    if (current == null || current.StudentId != studentId || current.Topic?.SchoolId != schoolId ||
                        current.AppType != appType || current.WorkspaceOpenId != expectedPracticeOpenGeneration ||
                        await PracticeClosureIntent.HasActiveAsync(db, claim.TargetId, stopping) || !current.Topic.IsPublished ||
                        !await PracticeDriveQueue.PracticeStudentStillAuthorizedAsync(db, current, stopping) ||
                        (create ? !current.IsPreparingFile || current.Status != PracticeStatus.InProgress ||
                            current.AccessMode != WorkspaceAccessMode.AnyoneCanEdit :
                            !PracticeDriveQueue.CanResumePractice(current, DateTime.Now) ||
                            !string.Equals(current.CloudFileId, expectedFileId, StringComparison.Ordinal))) return false;
                }
                else
                {
                    var aid = await db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == claim.TargetId)
                        .Select(a => (int?)a.AttemptId).SingleOrDefaultAsync(stopping);
                    if (!aid.HasValue) return false;
                    await ExamPracticeCaptureOutbox.LockAttemptAsync(db, aid.Value, stopping);
                    var current = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts)
                        .SingleOrDefaultAsync(a => a.Id == claim.TargetId, stopping);
                    if (current == null || current.StudentId != studentId || current.SchoolId != schoolId ||
                        current.Attempt.StudentId != studentId || current.Attempt.Exam.SchoolId != schoolId || current.AppType != appType ||
                        !ExamWorkflowService.HasResolvedExpirySchool(current.Attempt) ||
                        !await PracticeDriveQueue.ExamStudentStillAuthorizedAsync(db, current, stopping) ||
                        (create ? !string.IsNullOrEmpty(current.CloudFileId) || !PracticeDriveQueue.CanIssueExamWriter(current.Attempt, DateTime.Now) :
                            !PracticeDriveQueue.CanReopenExam(current, DateTime.Now) ||
                            !string.Equals(current.CloudFileId, expectedFileId, StringComparison.Ordinal))) return false;
                }

                // A bound reopen or recovered create marker must not point at another
                // business target. Case-insensitive SQL equality here is conservative.
                string candidateFileId = expectedFileId ?? preexistingCreateFileId;
                if (candidateFileId != null &&
                    (await db.StudentPractices.AsNoTracking().AnyAsync(p => p.CloudFileId == candidateFileId &&
                        (kind != PracticeKind || p.Id != claim.TargetId), stopping) ||
                     await db.ExamPracticeArtifacts.AsNoTracking().AnyAsync(a => a.CloudFileId == candidateFileId &&
                        (kind != ExamKind || a.Id != claim.TargetId), stopping))) return false;

                // Exact live issuer lease. A recovery lease (even expired until reconciled)
                // blocks later writers; indeterminate recovery after recycle remains HOLD.
                int lockResult = await db.Database.SqlQuery<int>(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource='ITExam.WriterIntent.Budget',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
SELECT @result;").SingleAsync(stopping);
                if (lockResult < 0) throw new WriterRecoveryPendingException();
                int blocked = await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents WITH (UPDLOCK,HOLDLOCK)
WHERE TargetKind=@kind AND TargetId=@target AND CompletedAtUtc IS NULL AND
 (RecoveryLeaseToken IS NOT NULL OR RecoveryUncertain=1);",
                    Arg("@kind", kind), Arg("@target", claim.TargetId)).SingleAsync(stopping);
                if (create && (await db.Database.SqlQuery<int>(@"
SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE RequestKey=@request AND
 (TargetKind<>@kind OR TargetId<>@target OR StudentId<>@student OR SchoolId<>@school);",
                    Arg("@request", requestKey), Arg("@kind", kind), Arg("@target", claim.TargetId),
                    Arg("@student", studentId), Arg("@school", schoolId)).SingleAsync(stopping) > 0 ||
                    await db.PracticeDriveJobs.AsNoTracking().AnyAsync(j => j.Id != claim.Id && j.DriveRequestKey == requestKey, stopping))) return false;
                int unresolved = await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE CompletedAtUtc IS NULL").SingleAsync(stopping);
                int total = await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeWriterIntents").SingleAsync(stopping);
                if (blocked > 0 || unresolved >= MaxUnresolved || total >= MaxRows)
                    throw new WriterRecoveryPendingException();

                int inserted = await db.Database.ExecuteSqlCommandAsync(@"
INSERT dbo.PracticeWriterIntents(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,
 RequestKey,ExpectedFileId,ExpectedPermissionId,StudentEmailHash,CreatedAtUtc,AvailableAtUtc)
SELECT @generation,@job,@kind,@target,@student,@school,@app,@request,@file,@permission,@hash,SYSUTCDATETIME(),SYSUTCDATETIME()
WHERE EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs WITH (UPDLOCK) WHERE Id=@job AND TargetId=@target
 AND LeaseToken=@generation AND LeaseUntilUtc>SYSUTCDATETIME());", stopping,
                    Arg("@generation", generation), Arg("@job", claim.Id), Arg("@kind", kind), Arg("@target", claim.TargetId),
                    Arg("@student", studentId), Arg("@school", schoolId), Arg("@app", (int)appType),
                    new SqlParameter("@request", SqlDbType.NVarChar, 64) { Value = (object)requestKey ?? DBNull.Value },
                    new SqlParameter("@file", SqlDbType.NVarChar, 128) { Value = (object)expectedFileId ?? DBNull.Value },
                    new SqlParameter("@permission", SqlDbType.NVarChar, 256) { Value = (object)expectedPermissionId ?? DBNull.Value },
                    new SqlParameter("@hash", SqlDbType.Char, 64) { Value = (object)IdentityHash(claim.StudentEmail) ?? DBNull.Value });
                if (inserted != 1) throw new DriveMutationLeaseLostException();
                tx.Commit();
                claim.WriterGeneration = generation;
                claim.WriterScopeStudentId = studentId;
                claim.WriterScopeSchoolId = schoolId;
                claim.WriterExpectedFileId = expectedFileId;
                claim.WriterExpectedPracticeOpenGeneration = expectedPracticeOpenGeneration;
                return true;
            }
        }

        // Sample only AFTER the awaited scope/lease SQL has returned. A blocked query
        // crossing the cutoff must not authorize an enabling HTTP retry using a stale now.
        internal static async Task<bool> AfterScopedExpiryQueryAsync(Func<CancellationToken, Task<DateTime?>> query,
            Func<DateTime> legacyNow, CancellationToken stopping)
        {
            DateTime? expiry = await query(stopping);
            stopping.ThrowIfCancellationRequested();
            return expiry.HasValue && expiry.Value > legacyNow();
        }

        internal static async Task<bool> ExamWriterWindowStillOpenAsync(PracticeDriveQueue.Claim claim, Guid generation,
            int attemptId, CancellationToken stopping)
        {
            using (var db = PracticeDriveQueue.OpenDb())
            {
                if (await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeDriveJobs
WHERE Id=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc>SYSUTCDATETIME()", claim.Id, generation).SingleAsync(stopping) != 1)
                    return false;
                return await AfterScopedExpiryQueryAsync(ct => db.ExamPracticeArtifacts.AsNoTracking().Where(a =>
                        a.Id == claim.TargetId && a.AttemptId == attemptId && a.StudentId == claim.WriterScopeStudentId &&
                        a.SchoolId == claim.WriterScopeSchoolId && a.Attempt.StudentId == claim.WriterScopeStudentId &&
                        a.Attempt.Exam.SchoolId == claim.WriterScopeSchoolId && a.Attempt.Status == ExamAttemptStatus.Doing &&
                        a.Attempt.VoidedAtUtc == null && a.Attempt.Student.IsActive && a.Attempt.Student.Role == UserRole.Student &&
                        a.Attempt.Student.SchoolId == claim.WriterScopeSchoolId &&
                        (!a.Attempt.ClassId.HasValue || a.Attempt.SchoolClass.SchoolId == claim.WriterScopeSchoolId) &&
                        (claim.WriterExpectedFileId == null ? a.CloudFileId == null : a.CloudFileId == claim.WriterExpectedFileId))
                    .Select(a => (DateTime?)a.Attempt.ExpiresAt).SingleOrDefaultAsync(ct),
                    () => DateTime.UtcNow.ToLocalTime(), stopping);
            }
        }

        // An observed result is not an SQL acknowledgement. Persist it independently of
        // the apply transaction; if this write fails/crashes, the pre-effect row remains dirty.
        internal static async Task ObserveAsync(PracticeDriveQueue.Claim claim, string fileId, string permissionId, CancellationToken stopping)
        {
            if (!claim.WriterGeneration.HasValue) throw new InvalidOperationException("Writer intent missing.");
            using (var db = PracticeDriveQueue.OpenDb())
            {
                int updated = await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeWriterIntents SET ObservedFileId=@file,ObservedPermissionId=@permission,ObservedAtUtc=SYSUTCDATETIME()
WHERE GenerationId=@generation AND ObservedAtUtc IS NULL AND CompletedAtUtc IS NULL
AND (ExpectedFileId IS NULL OR ExpectedFileId COLLATE Latin1_General_100_BIN2=@file COLLATE Latin1_General_100_BIN2);", stopping,
                    Arg("@file", fileId), Arg("@permission", permissionId), Arg("@generation", claim.WriterGeneration.Value));
                if (updated != 1) throw new DriveMutationLeaseLostException();
                claim.WriterObservedFileId = fileId;
                claim.WriterObservedPermissionId = permissionId;
            }
        }

        // Called only after exact lease-owned SQL apply has saved the known file/permission.
        // The grant ACK is not closure proof: retain even observed, successfully applied
        // generations until independent known-scope lock/readback verifies containment.
        internal static Task<int> RecordOpenAckAsync(ItExamDbContext db, Guid? generation, CancellationToken stopping)
        {
            if (!generation.HasValue) return Task.FromResult(0);
            return db.Database.ExecuteSqlCommandAsync(@"
UPDATE j SET AppliedAtUtc=SYSUTCDATETIME(),AvailableAtUtc=DATEADD(second,@delay,SYSUTCDATETIME())
FROM dbo.PracticeWriterIntents j
WHERE j.GenerationId=@generation AND j.ObservedAtUtc IS NOT NULL AND j.AppliedAtUtc IS NULL AND j.CompletedAtUtc IS NULL
AND j.RecoveryLeaseToken IS NULL AND j.RecoveryUncertain=0 AND (
 (j.TargetKind=1 AND EXISTS (SELECT 1 FROM dbo.StudentPractices p JOIN dbo.PracticeTopics t ON t.Id=p.TopicId
 JOIN dbo.Users u ON u.Id=p.StudentId JOIN dbo.Classes c ON c.Id=u.ClassId
 WHERE p.Id=j.TargetId AND p.StudentId=j.StudentId AND t.SchoolId=j.SchoolId AND p.AppType=j.AppType
 AND u.SchoolId=j.SchoolId AND u.IsActive=1 AND u.Role=@studentRole AND t.IsPublished=1 AND c.Grade=t.Grade
 AND (p.ClassId IS NULL OR p.ClassId=u.ClassId)
 AND p.CloudFileId COLLATE Latin1_General_100_BIN2=j.ObservedFileId COLLATE Latin1_General_100_BIN2
 AND p.PermissionId COLLATE Latin1_General_100_BIN2=j.ObservedPermissionId COLLATE Latin1_General_100_BIN2 AND p.Status=@inProgress
 AND p.AccessMode=@edit AND p.EditExpiresAt>@localNow))
 OR
 (j.TargetKind=2 AND EXISTS (SELECT 1 FROM dbo.ExamPracticeArtifacts a JOIN dbo.ExamAttempts e ON e.Id=a.AttemptId
 JOIN dbo.Exams ex ON ex.Id=e.ExamId JOIN dbo.Users u ON u.Id=e.StudentId
 LEFT JOIN dbo.Classes c ON c.Id=e.ClassId
 WHERE a.Id=j.TargetId AND a.StudentId=j.StudentId AND a.SchoolId=j.SchoolId AND e.StudentId=j.StudentId
 AND ex.SchoolId=j.SchoolId AND u.SchoolId=j.SchoolId AND u.IsActive=1 AND u.Role=@studentRole
 AND (e.ClassId IS NULL OR c.SchoolId=j.SchoolId)
 AND a.AppType=j.AppType AND a.CloudFileId COLLATE Latin1_General_100_BIN2=j.ObservedFileId COLLATE Latin1_General_100_BIN2
 AND a.PermissionId COLLATE Latin1_General_100_BIN2=j.ObservedPermissionId COLLATE Latin1_General_100_BIN2
 AND a.EditUrl IS NOT NULL AND a.DriveLockedAt IS NULL AND e.Status=@doing AND e.VoidedAtUtc IS NULL AND e.ExpiresAt>@localNow))
);", stopping, Arg("@generation", generation.Value), Arg("@inProgress", (int)PracticeStatus.InProgress),
                Arg("@edit", (int)WorkspaceAccessMode.AnyoneCanEdit), Arg("@doing", (int)ExamAttemptStatus.Doing),
                Arg("@localNow", DateTime.Now), Arg("@delay", RescanSeconds), Arg("@studentRole", (int)UserRole.Student));
        }

        internal static Task<int> RevokeUncommittedAckAsync(ItExamDbContext db, Guid generation, CancellationToken stopping) =>
            db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET AppliedAtUtc=NULL,AvailableAtUtc=SYSUTCDATETIME()
WHERE GenerationId=@generation AND CompletedAtUtc IS NULL;", stopping, Arg("@generation", generation));

        private static async Task<Intent> ClaimRecoveryAsync(Guid token, CancellationToken stopping)
        {
            using (var db = PracticeDriveQueue.OpenDb())
            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                // A currently live create/reopen job for the same target is exclusive with recovery.
                // Recovery leases left by a crash are sticky-indeterminate, never silently expired.
                var row = await db.Database.SqlQuery<Intent>(@"
;WITH next_intent AS (
 SELECT TOP(1) j.* FROM dbo.PracticeWriterIntents j WITH (UPDLOCK,READPAST,READCOMMITTEDLOCK)
 WHERE j.CompletedAtUtc IS NULL AND j.AvailableAtUtc<=SYSUTCDATETIME()
 AND (j.RecoveryLeaseUntilUtc IS NULL OR j.RecoveryLeaseUntilUtc<=SYSUTCDATETIME())
 AND (j.TargetKind<>1 OR NOT EXISTS(SELECT 1 FROM dbo.PracticeClosureIntents c WITH (READCOMMITTEDLOCK)
   WHERE c.PracticeId=j.TargetId AND c.CompletedAtUtc IS NULL AND c.State=0))
 AND NOT EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs w WITH (READCOMMITTEDLOCK) WHERE w.TargetId=j.TargetId
   AND ((j.TargetKind=1 AND w.Kind IN (2,6)) OR (j.TargetKind=2 AND w.Kind IN (1,5)))
   AND w.LeaseToken IS NOT NULL AND w.LeaseUntilUtc>SYSUTCDATETIME())
 ORDER BY j.AvailableAtUtc,j.CreatedAtUtc,j.GenerationId
)
UPDATE next_intent SET RecoveryUncertain=CASE WHEN RecoveryLeaseToken IS NOT NULL THEN 1 ELSE RecoveryUncertain END,
 RecoveryLeaseToken=@token,RecoveryLeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME()),
 Attempts=CASE WHEN Attempts<10000 THEN Attempts+1 ELSE Attempts END
OUTPUT inserted.*;", Arg("@token", token), Arg("@seconds", LeaseSeconds)).SingleOrDefaultAsync(stopping);
                tx.Commit();
                return row;
            }
        }

        private static async Task<bool> RenewAsync(Intent row, Guid token, CancellationToken stopping)
        {
            using (var db = PracticeDriveQueue.OpenDb())
                return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeWriterIntents SET RecoveryLeaseUntilUtc=DATEADD(second,@seconds,SYSUTCDATETIME())
WHERE GenerationId=@generation AND CompletedAtUtc IS NULL AND RecoveryLeaseToken=@token AND RecoveryLeaseUntilUtc>SYSUTCDATETIME()
AND (@kind<>1 OR NOT EXISTS(SELECT 1 FROM dbo.PracticeClosureIntents c WITH (READCOMMITTEDLOCK)
 WHERE c.PracticeId=@target AND c.CompletedAtUtc IS NULL AND c.State=0))
AND NOT EXISTS(SELECT 1 FROM dbo.PracticeDriveJobs w WITH (READCOMMITTEDLOCK) WHERE w.TargetId=@target
 AND ((@kind=1 AND w.Kind IN(2,6)) OR (@kind=2 AND w.Kind IN(1,5)))
 AND w.LeaseToken IS NOT NULL AND w.LeaseUntilUtc>SYSUTCDATETIME());",
                    stopping, Arg("@seconds", LeaseSeconds), Arg("@generation", row.GenerationId), Arg("@token", token),
                    Arg("@target", row.TargetId), Arg("@kind", row.TargetKind)) == 1;
        }

        private enum TargetState { Open, Closed, Submitted, Orphan, ScopeMismatch }

        private static async Task<TargetState> TargetAsync(Intent row, string fileId, CancellationToken stopping)
        {
            using (var db = PracticeDriveQueue.OpenDb())
            {
                // No mutation of a file referenced by another target, even if an exact marker exists.
                bool otherPractice = await db.StudentPractices.AsNoTracking().AnyAsync(p => p.CloudFileId == fileId &&
                    (row.TargetKind != PracticeKind || p.Id != row.TargetId), stopping);
                bool otherExam = await db.ExamPracticeArtifacts.AsNoTracking().AnyAsync(candidate => candidate.CloudFileId == fileId &&
                    (row.TargetKind != ExamKind || candidate.Id != row.TargetId), stopping);
                if (otherPractice || otherExam) return TargetState.ScopeMismatch;
                if (row.TargetKind == PracticeKind)
                {
                    var p = await db.StudentPractices.AsNoTracking().Include(x => x.Topic).SingleOrDefaultAsync(x => x.Id == row.TargetId, stopping);
                    if (p == null || !string.Equals(p.CloudFileId, fileId, StringComparison.Ordinal)) return TargetState.Orphan;
                    if (p.StudentId != row.StudentId || (int)p.AppType != row.AppType ||
                        (p.Topic?.SchoolId.HasValue == true && p.Topic.SchoolId.Value != row.SchoolId))
                        return TargetState.ScopeMismatch;
                    // Missing current school metadata cannot authorize open/reader publication,
                    // but the original journal still proves this exact known owner file.
                    if (p.Topic?.SchoolId.HasValue != true || await PracticeClosureIntent.HasActiveAsync(db, p.Id, stopping))
                        return TargetState.Closed;
                    if (p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && p.EditExpiresAt > DateTime.Now &&
                        PracticeDriveQueue.CanResumePractice(p, DateTime.Now) && p.Topic.IsPublished &&
                        await PracticeDriveQueue.PracticeStudentStillAuthorizedAsync(db, p, stopping)) return TargetState.Open;
                    return p.Status == PracticeStatus.Submitted || p.Status == PracticeStatus.Reviewed || p.Status == PracticeStatus.Graded
                        ? TargetState.Submitted : TargetState.Closed;
                }
                var a = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts.AsNoTracking())
                    .SingleOrDefaultAsync(x => x.Id == row.TargetId, stopping);
                if (a == null || !string.Equals(a.CloudFileId, fileId, StringComparison.Ordinal)) return TargetState.Orphan;
                if (a.StudentId != row.StudentId || a.SchoolId != row.SchoolId || a.Attempt.StudentId != row.StudentId ||
                    (a.Attempt.Exam.SchoolId.HasValue && a.Attempt.Exam.SchoolId.Value != row.SchoolId) ||
                    (int)a.AppType != row.AppType) return TargetState.ScopeMismatch;
                if (!ExamWorkflowService.HasResolvedExpirySchool(a.Attempt)) return TargetState.Closed;
                if (PracticeDriveQueue.CanReopenExam(a, DateTime.Now) &&
                    await PracticeDriveQueue.ExamStudentStillAuthorizedAsync(db, a, stopping)) return TargetState.Open;
                return ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(a) ? TargetState.Submitted : TargetState.Closed;
            }
        }

        internal static async Task<bool> ProcessRecoveryAsync(IPracticeWriterRecoveryStorage storage, CancellationToken stopping)
        {
            if (QaIsolation.Enabled || storage == null) return false;
            stopping.ThrowIfCancellationRequested();
            Guid token = Guid.NewGuid();
            var row = await ClaimRecoveryAsync(token, stopping);
            if (row == null) return false;
            string category = null;
            bool verified = false, mutationStarted = false, mutationObserved = false, rearmCleared = false;
            // If the process stops during remote work, the durable lease remains; the next
            // claimant marks recovery itself uncertain and holds future writer generations.
            using (var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token))
            using (var fence = new DriveMutationLease(ct => RenewAsync(row, token, ct), timeout.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    var fileId = await storage.ResolveWriterIntentFileAsync(row.RequestKey,
                        row.ObservedFileId ?? row.ExpectedFileId, (WorkspaceAppType)row.AppType, timeout.Token);
                    if (string.IsNullOrWhiteSpace(fileId)) category = "file-not-observed";
                    else
                    {
                        var state = await TargetAsync(row, fileId, timeout.Token);
                        if (state == TargetState.ScopeMismatch) category = "scope-hold";
                        else if (state == TargetState.Open) category = "target-open";
                        else
                        {
                            await DriveMutationLease.CheckAsync(true, timeout.Token);
                            // Record the business re-arm obligation before any mutation. A crash
                            // after containment but before re-arm cannot lose this obligation.
                            if (state != TargetState.Orphan)
                            {
                                using (var db = PracticeDriveQueue.OpenDb())
                                    if (await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeWriterIntents SET RearmPending=1
WHERE GenerationId=@generation AND RecoveryLeaseToken=@token AND RecoveryLeaseUntilUtc>SYSUTCDATETIME();",
                                        timeout.Token, Arg("@generation", row.GenerationId), Arg("@token", token)) != 1)
                                        throw new DriveMutationLeaseLostException();
                            }
                            mutationStarted = true;
                            bool changed = await storage.ContainWriterIntentAsync(row.RequestKey, fileId, (WorkspaceAppType)row.AppType,
                                row.ObservedPermissionId ?? row.ExpectedPermissionId, row.StudentEmailHash,
                                state == TargetState.Submitted, timeout.Token);
                            mutationObserved = true;
                            await DriveMutationLease.CheckAsync(true, timeout.Token);
                            // Existing normal capture/expiry state machine owns publication and
                            // submission receipts. If recovery changed bound ACL, or an earlier
                            // crash left an obligation, re-arm before completing the journal pass.
                            if ((changed || row.RearmPending) && state != TargetState.Orphan)
                                await PracticeDriveQueue.ReconcileWriterIntentAsync(row.TargetKind, row.TargetId, row.StudentId,
                                    row.SchoolId, fileId, timeout.Token);
                            rearmCleared = true;
                            verified = true;
                        }
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && stopping.IsCancellationRequested))
                {
                    category = PracticeDrawingUploadOutbox.SafeFailureCategory("recovery", ex);
                    Trace.TraceWarning("Writer intent recovery deferred: {0}", category);
                }
            }
            // Never retire an unobserved original effect, even after a clean readback today.
            // Likewise a reclaimed recovery lease may have a late remote containment operation.
            using (var db = PracticeDriveQueue.OpenDb())
                await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeWriterIntents SET
 VerifiedAtUtc=CASE WHEN @verified=1 THEN SYSUTCDATETIME() ELSE VerifiedAtUtc END,
 RecoveryUncertain=CASE WHEN @uncertain=1 THEN 1 ELSE RecoveryUncertain END,
 RearmPending=CASE WHEN @rearmCleared=1 THEN 0 ELSE RearmPending END,
 CompletedAtUtc=CASE WHEN @verified=1 AND ObservedAtUtc IS NOT NULL AND RecoveryUncertain=0 AND @uncertain=0 AND @rearmCleared=1 THEN SYSUTCDATETIME() ELSE NULL END,
 AvailableAtUtc=CASE WHEN @verified=1 AND ObservedAtUtc IS NOT NULL AND RecoveryUncertain=0 AND @uncertain=0 AND @rearmCleared=1 THEN NULL ELSE DATEADD(second,@delay,SYSUTCDATETIME()) END,
 RecoveryLeaseToken=NULL,RecoveryLeaseUntilUtc=NULL,ErrorCode=@error
WHERE GenerationId=@generation AND RecoveryLeaseToken=@token AND RecoveryLeaseUntilUtc>SYSUTCDATETIME();",
                    stopping, Arg("@verified", verified ? 1 : 0), Arg("@uncertain", mutationStarted && !mutationObserved ? 1 : 0),
                    Arg("@rearmCleared", rearmCleared ? 1 : 0), Arg("@delay", RescanSeconds),
                    new SqlParameter("@error", SqlDbType.NVarChar, 64) { Value = (object)category ?? DBNull.Value },
                    Arg("@generation", row.GenerationId), Arg("@token", token));
            return true;
        }

        internal static async Task CollectAsync(CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return;
            using (var db = PracticeDriveQueue.OpenDb())
                await db.Database.ExecuteSqlCommandAsync(@"
DELETE TOP(200) FROM dbo.PracticeWriterIntents
WHERE CompletedAtUtc<DATEADD(day,-7,SYSUTCDATETIME()) AND ObservedAtUtc IS NOT NULL
AND RecoveryUncertain=0 AND RecoveryLeaseToken IS NULL;", stopping);
        }
    }
}
