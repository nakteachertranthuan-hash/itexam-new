using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;

namespace itexam_v2.Services.Practices
{
    /// <summary>
    /// Hàng đợi Google Drive lưu trong SQL Server: tạo tệp bài làm (bài thi, bài thực hành) và khóa tệp thực hành hết giờ.
    /// Yêu cầu chỉ ghi một dòng PracticeDriveJobs trong giao dịch; Drive được gọi sau đó bởi worker, ngoài giao dịch SQL,
    /// nên việc vẫn còn sau khi IIS tái chế app pool. Giới hạn đồng thời và thử lại 429 vẫn do DriveHttpClientFactory/DriveRetry đảm nhận.
    /// </summary>
    internal static class PracticeDriveQueue
    {
        internal const string PreparingMessage = "Đang chuẩn bị tệp…";
        internal const string FailedMessage = "Chưa tạo được tệp bài làm trên Google Drive. Hãy bấm mở lại để thử lần nữa.";
        internal const int MaxAttempts = 6;
        internal const int LeaseSeconds = 120;
        internal static readonly TimeSpan LockRetryDelay = TimeSpan.FromMinutes(5);
        internal static Func<ItExamDbContext> OpenDb = () => new ItExamDbContext();

        internal static async Task<PracticeDriveJob> FindForUpdateAsync(ItExamDbContext db, PracticeDriveJobKind kind, int targetId)
        {
            await db.Database.SqlQuery<int>(
                "SELECT Id FROM dbo.PracticeDriveJobs WITH (UPDLOCK, HOLDLOCK) WHERE Kind = @p0 AND TargetId = @p1", (int)kind, targetId)
                .ToListAsync();
            return await db.PracticeDriveJobs.FirstOrDefaultAsync(j => j.Kind == kind && j.TargetId == targetId);
        }

        /// <summary>
        /// Thêm việc hoặc kích hoạt lại việc đã thất bại. Gọi trong giao dịch đang khóa dòng đích (lượt thi hoặc bài thực hành).
        /// </summary>
        internal static async Task<PracticeDriveJob> EnqueueAsync(ItExamDbContext db, PracticeDriveJobKind kind, int targetId,
            string templateFileId = null, string fileName = null, string studentEmail = null)
        {
            QaIsolation.ThrowIfEnabled();
            var job = await FindForUpdateAsync(db, kind, targetId);
            if (job == null)
            {
                job = new PracticeDriveJob
                {
                    Kind = kind,
                    TargetId = targetId,
                    TemplateFileId = templateFileId,
                    FileName = fileName,
                    StudentEmail = studentEmail,
                    AvailableAtUtc = DateTime.UtcNow,
                    CreatedAtUtc = DateTime.UtcNow
                };
                db.PracticeDriveJobs.Add(job);
                return job;
            }

            if (job.LeaseToken.HasValue && job.LeaseUntilUtc > DateTime.UtcNow)
                return job;
            Rearm(job, DateTime.UtcNow);
            if (kind != PracticeDriveJobKind.LockPracticeFile)
            {
                job.TemplateFileId = templateFileId;
                job.FileName = fileName;
                job.StudentEmail = studentEmail;
            }
            return job;
        }

        /// <summary>
        /// Xếp việc khóa tệp hết giờ một lần; việc đang chờ/thử lại giữ nguyên lịch giãn cách.
        /// Bài chỉ được ghi là đã nộp sau khi Drive đã khóa tệp (xem LockPracticeFileAsync).
        /// </summary>
        internal static async Task<bool> EnqueueExpiryLockAsync(ItExamDbContext db, int practiceId)
        {
            QaIsolation.ThrowIfEnabled();
            if (await FindForUpdateAsync(db, PracticeDriveJobKind.LockPracticeFile, practiceId) != null)
                return false;
            await EnqueueAsync(db, PracticeDriveJobKind.LockPracticeFile, practiceId);
            return true;
        }

        internal static void Rearm(PracticeDriveJob job, DateTime nowUtc)
        {
            if (job.LeaseToken.HasValue && job.LeaseUntilUtc > nowUtc)
                return;
            job.Attempts = 0;
            job.AvailableAtUtc = nowUtc;
            job.FailedAtUtc = null;
            job.LastError = null;
            job.LeaseToken = null;
            job.LeaseUntilUtc = null;
        }

        // A terminal success is retained until the UI consumes it: polling must not enqueue another reopen.
        internal static bool IsReopenCompleted(PracticeDriveJob job) =>
            job != null && (job.Kind == PracticeDriveJobKind.ReopenExamFile || job.Kind == PracticeDriveJobKind.ReopenPracticeFile) &&
            !job.AvailableAtUtc.HasValue && !job.LeaseToken.HasValue && !job.FailedAtUtc.HasValue;

        internal static bool IsReopenPending(PracticeDriveJob job) =>
            job != null && (job.AvailableAtUtc.HasValue || job.LeaseToken.HasValue);

        internal static async Task<bool> HasPendingReopenAsync(ItExamDbContext db, int practiceId) =>
            IsReopenPending(await FindForUpdateAsync(db, PracticeDriveJobKind.ReopenPracticeFile, practiceId));

        internal static bool CanResumePractice(StudentPractice practice, DateTime now) =>
            practice != null && practice.AppType != WorkspaceAppType.DrawIO && !practice.IsPreparingFile &&
            practice.UsesPrivateStorage && practice.Status == PracticeStatus.InProgress &&
            PracticeWorkspaceService.ReopenBlockReason(practice) == null &&
            !(practice.EditExpiresAt <= now);

        // Google writer access ends at the actual exam cutoff. The 30-second answer
        // transport grace remains solely for existing ordinary/drawing answer acknowledgements.
        internal static bool CanIssueExamWriter(ExamAttempt attempt, DateTime now) =>
            attempt != null && attempt.Status == ExamAttemptStatus.Doing && !attempt.VoidedAtUtc.HasValue &&
            attempt.ExpiresAt > now;

        internal static bool CanReopenExam(ExamPracticeArtifact artifact, DateTime now) =>
            artifact != null && artifact.AppType != WorkspaceAppType.DrawIO && artifact.CloudFileId != null &&
            artifact.EditUrl != null && !artifact.DriveLockedAt.HasValue && CanIssueExamWriter(artifact.Attempt, now);

        internal static async Task CancelPendingAsync(ItExamDbContext db, PracticeDriveJobKind kind, int targetId)
        {
            QaIsolation.ThrowIfEnabled();
            var job = await FindForUpdateAsync(db, kind, targetId);
            if (job != null && !(job.LeaseToken.HasValue && job.LeaseUntilUtc > DateTime.UtcNow))
                db.PracticeDriveJobs.Remove(job);
        }

        /// <summary>
        /// Hết giờ bài thực hành: xếp việc khóa tệp Drive (không gọi Drive trong giao dịch); worker đóng bài sau khi khóa xong.
        /// </summary>
        internal static async Task SweepExpiredPracticesAsync(CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return;
            List<int> ids;
            using (var db = OpenDb())
            {
                DateTime now = DateTime.Now;
                // Exclude fenced targets in the bounded SQL selection itself so pending
                // closures cannot starve healthy expiry jobs.
                ids = await db.Database.SqlQuery<int>(@"
SELECT TOP(200) p.Id FROM dbo.StudentPractices p
WHERE p.AccessMode=@p0 AND p.EditExpiresAt<=@p1 AND LEFT(p.PermissionId,7)='u:link:'
 AND NOT EXISTS(SELECT 1 FROM dbo.PracticeDriveJobs j WHERE j.Kind=3 AND j.TargetId=p.Id)
 AND NOT EXISTS(SELECT 1 FROM dbo.PracticeClosureIntents c WHERE c.PracticeId=p.Id AND c.CompletedAtUtc IS NULL)
ORDER BY p.Id;", (int)WorkspaceAccessMode.AnyoneCanEdit, now).ToListAsync(stopping);
            }

            foreach (int id in ids)
            {
                stopping.ThrowIfCancellationRequested();
                try
                {
                    await ExpirePracticeAsync(id);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Practice expiry will be retried: practiceId={0}; exception={1}", id, ex.GetType().Name);
                }
            }
        }

        internal static async Task<bool> ExpirePracticeAsync(int practiceId)
        {
            if (QaIsolation.Enabled) return false;
            using (var db = OpenDb())
            using (var transaction = db.Database.BeginTransaction())
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practiceId);
                if (await PracticeClosureIntent.HasActiveAsync(db, practiceId)) return false;
                var practice = await db.StudentPractices.FindAsync(practiceId);
                DateTime now = DateTime.Now;
                bool expired = practice?.PermissionId?.StartsWith(StudentPractice.LinkPermissionPrefix, StringComparison.Ordinal) == true &&
                    practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.EditExpiresAt <= now;
                bool queued = expired && await EnqueueExpiryLockAsync(db, practiceId);
                if (queued)
                    await db.SaveChangesAsync();
                transaction.Commit();
                return queued;
            }
        }

        internal static TimeSpan RetryDelay(int attempt)
        {
            return TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Max(0, attempt - 1))));
        }

        /// <summary>
        /// Lỗi của một lần chạy: việc tạo tệp thử lại có giãn cách rồi dừng (học sinh bấm mở lại để thử tiếp);
        /// việc khóa tệp không bao giờ bỏ cuộc vì tệp còn mở quyền sửa.
        /// </summary>
        internal static bool ScheduleFailure(PracticeDriveJob job, int attempts, DateTime nowUtc, string error, bool permanent)
        {
            job.LastError = ExamPracticeRules.Truncate(error, 500);
            bool required = job.Kind == PracticeDriveJobKind.LockPracticeFile || job.Kind == PracticeDriveJobKind.ShareSubmittedPracticeFile;
            bool exhausted = attempts >= MaxAttempts || (permanent && !required);
            if (!exhausted)
            {
                job.AvailableAtUtc = nowUtc.Add(RetryDelay(attempts));
                return false;
            }

            bool firstFailure = !job.FailedAtUtc.HasValue;
            job.FailedAtUtc = job.FailedAtUtc ?? nowUtc;
            job.AvailableAtUtc = required ? nowUtc.Add(LockRetryDelay) : (DateTime?)null;
            return firstFailure;
        }

        internal sealed class Claim
        {
            public int Id { get; set; }
            public int Kind { get; set; }
            public int TargetId { get; set; }
            public int Attempts { get; set; }
            public string TemplateFileId { get; set; }
            public string FileName { get; set; }
            public string StudentEmail { get; set; }
            public string DriveRequestKey { get; set; }
            public PracticeDriveJobKind JobKind => (PracticeDriveJobKind)Kind;
            internal bool KeepCompleted { get; set; }
            internal Guid? WriterGeneration { get; set; }
            internal int WriterScopeStudentId { get; set; }
            internal int WriterScopeSchoolId { get; set; }
            internal string WriterExpectedFileId { get; set; }
            internal Guid? WriterExpectedPracticeOpenGeneration { get; set; }
            internal string WriterObservedFileId { get; set; }
            internal string WriterObservedPermissionId { get; set; }
        }

        private sealed class LeaseLostException : Exception { }

        /// <summary>
        /// Phần ghi SQL sau khi Drive chạy xong, trong giao dịch hoàn tất việc; trả về true khi cần đánh thức worker bài thi.
        /// Việc không có phần ghi (null) chỉ bị xóa.
        /// </summary>
        private delegate Task<bool> ApplyResult(ItExamDbContext db, CancellationToken stopping);

        internal static async Task<bool> ProcessNextAsync(IPracticeFileStorage storage, IPracticeFolderStore folderStore,
            CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return false;
            Guid token = Guid.NewGuid();
            Claim claim;
            using (var db = OpenDb())
            using (var claimTransaction = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                claim = await db.Database.SqlQuery<Claim>(@"
;WITH next_job AS (
    SELECT TOP (1) j.* FROM dbo.PracticeDriveJobs j WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE j.AvailableAtUtc <= SYSUTCDATETIME() AND (j.LeaseUntilUtc IS NULL OR j.LeaseUntilUtc <= SYSUTCDATETIME())
      AND (j.Kind NOT IN (2,3,4,6) OR NOT EXISTS (
          SELECT 1 FROM dbo.PracticeClosureIntents c WITH (READCOMMITTEDLOCK)
          WHERE c.PracticeId=j.TargetId AND c.CompletedAtUtc IS NULL))
      AND (j.Kind NOT IN (3, 4) OR NOT EXISTS (
          SELECT 1 FROM dbo.PracticeDriveJobs opening
          WHERE opening.Kind = 6 AND opening.TargetId = j.TargetId
            AND (opening.AvailableAtUtc IS NOT NULL OR opening.LeaseToken IS NOT NULL)))
    ORDER BY j.AvailableAtUtc, j.Id
)
UPDATE next_job SET Attempts=Attempts+1, LeaseToken=@p0, LeaseUntilUtc=DATEADD(second, @p1, SYSUTCDATETIME())
OUTPUT inserted.Id, inserted.Kind, inserted.TargetId, inserted.Attempts, inserted.TemplateFileId, inserted.FileName,
    inserted.StudentEmail, inserted.DriveRequestKey;", token, LeaseSeconds).SingleOrDefaultAsync(stopping);
                claimTransaction.Commit();
            }
            if (claim == null)
                return false;

            ApplyResult apply = null;
            string error = null;
            bool permanent = false;
            using (var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var renewing = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            using (var fence = new DriveMutationLease(ct => RenewLeaseOnceAsync(claim.Id, token, ct), operation.Token))
            {
                Task heartbeat = RenewLeaseAsync(claim.Id, token, renewing.Token, operation);
                try
                {
                    await DriveMutationLease.CheckAsync(true, operation.Token);
                    apply = await RunAsync(storage, folderStore, claim, token, operation.Token);
                    await DriveMutationLease.CheckAsync(true, operation.Token);
                }
                catch (LeaseLostException)
                {
                    return true;
                }
                catch (DriveMutationLeaseLostException)
                {
                    await ReconcileStaleReopenAsync(claim, stopping);
                    return true;
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested && !stopping.IsCancellationRequested)
                {
                    await ReconcileStaleReopenAsync(claim, stopping);
                    return true;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && stopping.IsCancellationRequested))
                {
                    error = DriveBusyException.IsBusy(ex) ? DriveBusyException.UserMessage : SafeErrors.PublicMessage(ex, "PracticeDrive.Job", "Chưa hoàn tất xử lý bài thực hành. Vui lòng thử lại.");
                    permanent = ex is InvalidOperationException;
                    Trace.TraceWarning("Practice Drive job failed: jobId={0}; kind={1}; try={2}; exception={3}",
                        claim.Id, claim.JobKind, claim.Attempts, ex.GetType().Name);
                }
                finally
                {
                    renewing.Cancel();
                    await heartbeat;
                }
            }

            await CompleteAsync(claim, token, apply, error, permanent, stopping);
            return true;
        }

        // If a writer-grant reply arrives after lease loss, the remote effect may have committed.
        // Do not use its result. Re-arm closure on a target already closed/reassigned, fencing any
        // older lock completion. This is compensation, not a claim of atomicity across SQL/Drive.
        private static async Task ReconcileStaleReopenAsync(Claim claim, CancellationToken stopping)
        {
            if (!claim.WriterGeneration.HasValue ||
                (claim.JobKind != PracticeDriveJobKind.ReopenExamFile && claim.JobKind != PracticeDriveJobKind.ReopenPracticeFile))
                return;
            try
            {
                using (var db = OpenDb())
                using (var transaction = db.Database.BeginTransaction())
                {
                    if (claim.JobKind == PracticeDriveJobKind.ReopenExamFile)
                    {
                        var attemptId = await db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == claim.TargetId)
                            .Select(a => (int?)a.AttemptId).SingleOrDefaultAsync(stopping);
                        if (!attemptId.HasValue) return;
                        await ExamPracticeCaptureOutbox.LockAttemptAsync(db, attemptId.Value, stopping);
                        var artifact = await db.ExamPracticeArtifacts.Include(a => a.Attempt.Exam)
                            .SingleOrDefaultAsync(a => a.Id == claim.TargetId, stopping);
                        if (artifact == null || artifact.StudentId != claim.WriterScopeStudentId ||
                            artifact.SchoolId != claim.WriterScopeSchoolId || artifact.Attempt.StudentId != claim.WriterScopeStudentId ||
                            (artifact.Attempt.Exam.SchoolId.HasValue && artifact.Attempt.Exam.SchoolId.Value != claim.WriterScopeSchoolId) ||
                            !string.Equals(artifact.CloudFileId, claim.WriterExpectedFileId, StringComparison.Ordinal) ||
                            (CanReopenExam(artifact, DateTime.Now) && await ExamStudentStillAuthorizedAsync(db, artifact, stopping))) return;

                        artifact.EditUrl = null;
                        artifact.DriveLockedAt = null;
                        artifact.SubmittedViewerVerifiedAtUtc = null;
                        artifact.SubmittedViewerError = "Quyền chỉnh sửa cần được xác minh lại.";
                        bool capture = ExamPracticeCaptureOutbox.IsSubmitted(artifact.Attempt.Status) && !artifact.Attempt.VoidedAtUtc.HasValue;
                        await ExamPracticeCaptureOutbox.RearmAfterStaleGrantAsync(db, artifact, capture, stopping);
                        await db.SaveChangesAsync(stopping);
                        transaction.Commit();
                        ExamPracticeCaptureWorker.Wake();
                        return;
                    }

                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, claim.TargetId);
                    var practice = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
                    if (practice == null || practice.Topic == null || practice.StudentId != claim.WriterScopeStudentId ||
                        practice.Topic.SchoolId != claim.WriterScopeSchoolId ||
                        practice.WorkspaceOpenId != claim.WriterExpectedPracticeOpenGeneration ||
                        !string.Equals(practice.CloudFileId, claim.WriterExpectedFileId, StringComparison.Ordinal) ||
                        await PracticeClosureIntent.HasActiveAsync(db, practice.Id, stopping)) return;
                    if (CanResumePractice(practice, DateTime.Now) && practice.Topic.IsPublished &&
                        await PracticeStudentStillAuthorizedAsync(db, practice, stopping)) return;
                    if (practice.Status == PracticeStatus.InProgress && !(practice.EditExpiresAt <= DateTime.Now))
                        PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: false);
                    var job = await FindForUpdateAsync(db, PracticeDriveJobKind.LockPracticeFile, practice.Id);
                    if (job == null)
                        await EnqueueAsync(db, PracticeDriveJobKind.LockPracticeFile, practice.Id);
                    else
                    {
                        job.LeaseToken = null;
                        job.LeaseUntilUtc = null;
                        Rearm(job, DateTime.UtcNow);
                    }
                    await db.SaveChangesAsync(stopping);
                    transaction.Commit();
                    PracticeDriveQueueWorker.Wake();
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Trace.TraceWarning("Stale Drive reopen reconciliation deferred: jobId={0}; exception={1}", claim.Id, ex.GetType().Name);
            }
        }

        internal static async Task ReconcileWriterIntentAsync(byte targetKind, int targetId, int studentId, int schoolId,
            string fileId, CancellationToken stopping)
        {
            using (var db = OpenDb())
            using (var tx = db.Database.BeginTransaction())
            {
                if (targetKind == PracticeWriterIntentJournal.ExamKind)
                {
                    var aid = await db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == targetId)
                        .Select(a => (int?)a.AttemptId).SingleOrDefaultAsync(stopping);
                    if (!aid.HasValue) return;
                    await ExamPracticeCaptureOutbox.LockAttemptAsync(db, aid.Value, stopping);
                    var artifact = await db.ExamPracticeArtifacts.Include(a => a.Attempt.Exam).SingleOrDefaultAsync(a => a.Id == targetId, stopping);
                    if (artifact == null || artifact.StudentId != studentId || artifact.SchoolId != schoolId ||
                        artifact.Attempt.StudentId != studentId ||
                        (artifact.Attempt.Exam.SchoolId.HasValue && artifact.Attempt.Exam.SchoolId.Value != schoolId) ||
                        artifact.CloudFileId != fileId) return;
                    if (CanReopenExam(artifact, DateTime.Now) && await ExamStudentStillAuthorizedAsync(db, artifact, stopping)) return;
                    artifact.EditUrl = null;
                    artifact.DriveLockedAt = null;
                    artifact.SubmittedViewerVerifiedAtUtc = null;
                    artifact.SubmittedViewerError = "Quyền chỉnh sửa cần được xác minh lại.";
                    bool capture = artifact.Attempt.Exam.SchoolId.HasValue &&
                        ExamPracticeCaptureOutbox.IsSubmitted(artifact.Attempt.Status) && !artifact.Attempt.VoidedAtUtc.HasValue;
                    await ExamPracticeCaptureOutbox.RearmAfterStaleGrantAsync(db, artifact, capture, stopping);
                    await db.SaveChangesAsync(stopping);
                    tx.Commit();
                    ExamPracticeCaptureWorker.Wake();
                    return;
                }
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, targetId);
                if (await PracticeClosureIntent.HasActiveAsync(db, targetId, stopping)) return;
                var practice = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == targetId, stopping);
                if (practice == null || practice.StudentId != studentId ||
                    (practice.Topic?.SchoolId.HasValue == true && practice.Topic.SchoolId.Value != schoolId) ||
                    practice.CloudFileId != fileId) return;
                if (practice.Topic?.SchoolId.HasValue != true)
                {
                    if (practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.Status == PracticeStatus.InProgress)
                        PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: false);
                    await db.SaveChangesAsync(stopping);
                    tx.Commit();
                    return; // direct containment succeeded, unresolved school never publishes
                }
                if (practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.EditExpiresAt > DateTime.Now &&
                    CanResumePractice(practice, DateTime.Now) && practice.Topic.IsPublished &&
                    await PracticeStudentStillAuthorizedAsync(db, practice, stopping)) return;
                if (practice.Status == PracticeStatus.InProgress && practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit &&
                    !(practice.EditExpiresAt <= DateTime.Now))
                    PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: false);
                await EnqueueExpiryLockAsync(db, practice.Id);
                await db.SaveChangesAsync(stopping);
                tx.Commit();
                PracticeDriveQueueWorker.Wake();
            }
        }

        private static Task<ApplyResult> RunAsync(IPracticeFileStorage storage, IPracticeFolderStore folderStore, Claim claim,
            Guid token, CancellationToken stopping)
        {
            switch (claim.JobKind)
            {
                case PracticeDriveJobKind.CreateExamFile:
                    return CreateExamFileAsync(storage, folderStore, claim, token, stopping);
                case PracticeDriveJobKind.CreatePracticeFile:
                    return CreatePracticeFileAsync(storage, folderStore, claim, token, stopping);
                case PracticeDriveJobKind.ReopenExamFile:
                    return ReopenExamFileAsync(storage, claim, token, stopping);
                case PracticeDriveJobKind.ReopenPracticeFile:
                    return ReopenPracticeFileAsync(storage, claim, token, stopping);
                case PracticeDriveJobKind.LockPracticeFile:
                case PracticeDriveJobKind.ShareSubmittedPracticeFile:
                    return LockPracticeFileAsync(storage, claim, stopping);
                default:
                    return Task.FromResult<ApplyResult>(null);
            }
        }

        /// <summary>
        /// Lưu mã yêu cầu vào việc trước khi gọi Drive: lần chạy lại dùng cùng mã nên tìm thấy tệp đã tạo.
        /// </summary>
        private static async Task<string> EnsureRequestKeyAsync(Claim claim, Guid token, CancellationToken stopping)
        {
            if (!string.IsNullOrEmpty(claim.DriveRequestKey))
                return claim.DriveRequestKey;

            string requestKey = Guid.NewGuid().ToString("N");
            using (var db = OpenDb())
            {
                int updated = await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDriveJobs SET DriveRequestKey=@p2
WHERE Id=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc > SYSUTCDATETIME() AND DriveRequestKey IS NULL;", stopping, claim.Id, token, requestKey);
                if (updated != 1)
                    throw new LeaseLostException();
            }
            claim.DriveRequestKey = requestKey;
            return requestKey;
        }

        private static async Task<ApplyResult> CreateExamFileAsync(IPracticeFileStorage storage, IPracticeFolderStore folderStore,
            Claim claim, Guid token, CancellationToken stopping)
        {
            ExamPracticeArtifact artifact;
            List<PracticeFolderSegment> folderPath = null;
            using (var db = OpenDb())
            {
                artifact = await db.ExamPracticeArtifacts.AsNoTracking().Include(a => a.Attempt.Exam)
                    .SingleOrDefaultAsync(a => a.Id == claim.TargetId, stopping);
                if (artifact == null || artifact.CloudFileId != null || artifact.AppType == WorkspaceAppType.DrawIO)
                    return null;
                if (artifact.StorageVersion == PracticeStorageVersions.V2)
                    folderPath = await ExamFolderPathAsync(db, artifact, stopping);
            }

            string requestKey = await EnsureRequestKeyAsync(claim, token, stopping);
            string folderId = folderPath == null ? null : await new PracticeFolderResolver(folderStore, storage).ResolveAsync(folderPath);
            var recoveryStore = storage as IPracticeWriterRecoveryStorage;
            var existingFileId = recoveryStore == null ? null :
                await recoveryStore.ResolveWriterIntentFileAsync(requestKey, null, artifact.AppType, stopping);
            if (!await PracticeWriterIntentJournal.BeginAsync(claim, token, artifact.StudentId, artifact.SchoolId,
                artifact.AppType, requestKey, null, null, stopping, existingFileId)) return null;
            CloudFileMetadata file;
            string permissionId;
            using (var window = new PracticeWriterGrantWindow(ct =>
                PracticeWriterIntentJournal.ExamWriterWindowStillOpenAsync(claim, token, artifact.AttemptId, ct)))
                (file, permissionId) = await storage.CreatePracticeFileOnceAsync(requestKey, claim.TemplateFileId, claim.FileName,
                    ExamPracticeRules.DocTypeFor(artifact.AppType), claim.StudentEmail, folderId);
            await PracticeWriterIntentJournal.ObserveAsync(claim, file.CloudFileId, permissionId, stopping);

            return async (db, ct) =>
            {
                await ExamPracticeCaptureOutbox.LockAttemptAsync(db, artifact.AttemptId, ct);
                var tracked = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts)
                    .SingleOrDefaultAsync(a => a.Id == artifact.Id, ct);
                if (tracked == null || tracked.CloudFileId != null || tracked.StudentId != artifact.StudentId ||
                    tracked.SchoolId != artifact.SchoolId || tracked.AttemptId != artifact.AttemptId || tracked.AppType != artifact.AppType ||
                    tracked.Attempt.StudentId != artifact.StudentId ||
                    (tracked.Attempt.Exam.SchoolId.HasValue && tracked.Attempt.Exam.SchoolId.Value != artifact.SchoolId))
                    return false; // observed detached object remains journaled as an orphan
                bool authorized = ExamWorkflowService.HasResolvedExpirySchool(tracked.Attempt) &&
                    await ExamStudentStillAuthorizedAsync(db, tracked, ct);
                return await StoreExamFileAsync(db, tracked, file, permissionId, DateTime.UtcNow.ToLocalTime(), authorized);
            };
        }

        /// <summary>
        /// Lưu tệp đã tạo vào bài làm. Lượt thi đã kết thúc thì không trả đường dẫn sửa và xếp việc khóa/thu bài vào hàng đợi bài thi.
        /// Trả về true khi cần đánh thức worker bài thi.
        /// </summary>
        internal static async Task<bool> StoreExamFileAsync(ItExamDbContext db, ExamPracticeArtifact artifact, CloudFileMetadata file,
            string permissionId, DateTime now, bool authorized = true)
        {
            QaIsolation.ThrowIfEnabled();
            var attempt = artifact.Attempt;
            bool open = authorized && CanIssueExamWriter(attempt, now);
            artifact.CloudFileId = file.CloudFileId;
            artifact.PermissionId = permissionId;
            artifact.EditUrl = open ? file.EmbedEditUrl ?? file.WebViewLink : null;
            artifact.UpdatedAt = now;
            if (open)
                return false;

            bool capture = ExamPracticeCaptureOutbox.IsSubmitted(attempt.Status) && !attempt.VoidedAtUtc.HasValue &&
                artifact.CapturedAt == null && artifact.CaptureError == null;
            return await ExamPracticeCaptureOutbox.EnqueueAsync(db, artifact, attempt.SubmitTime, attempt.ExpiresAt, capture,
                useLegacyCutoff: capture);
        }

        private static async Task<List<PracticeFolderSegment>> ExamFolderPathAsync(ItExamDbContext db, ExamPracticeArtifact artifact,
            CancellationToken stopping)
        {
            var attempt = artifact.Attempt;
            var student = await db.Users.AsNoTracking().Where(u => u.Id == artifact.StudentId)
                .Select(u => new { u.ClassId }).FirstOrDefaultAsync(stopping);
            string schoolCode = await db.Schools.AsNoTracking().Where(sc => sc.Id == artifact.SchoolId)
                .Select(sc => sc.SchoolCode).FirstOrDefaultAsync(stopping);
            int? classId = attempt.ClassId ?? student?.ClassId;
            var schoolClass = classId.HasValue
                ? await db.Classes.AsNoTracking().Where(c => c.Id == classId.Value)
                    .Select(c => new { c.ClassName, c.SchoolYear, c.Grade }).FirstOrDefaultAsync(stopping)
                : null;
            string schoolYear = PracticeFolderPaths.SchoolYearOf(schoolClass?.SchoolYear, attempt.StartTime);
            return PracticeFolderPaths.ForExam(artifact.SchoolId, schoolCode, schoolYear, attempt.ExamId, attempt.Exam?.Title,
                classId, schoolClass?.ClassName, schoolClass?.Grade ?? attempt.Exam?.Grade);
        }

        private static async Task<ApplyResult> CreatePracticeFileAsync(IPracticeFileStorage storage, IPracticeFolderStore folderStore,
            Claim claim, Guid token, CancellationToken stopping)
        {
            StudentPractice practice;
            List<PracticeFolderSegment> folderPath = null;
            using (var db = OpenDb())
            {
                practice = await db.StudentPractices.AsNoTracking().Include(p => p.Topic)
                    .SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
                if (practice == null || !practice.IsPreparingFile || practice.Topic == null)
                    return null;
                if (practice.StorageVersion == PracticeStorageVersions.V2)
                    folderPath = await PracticeFolderPathAsync(db, practice, stopping);
            }

            string requestKey = await EnsureRequestKeyAsync(claim, token, stopping);
            string folderId = folderPath == null ? null : await new PracticeFolderResolver(folderStore, storage).ResolveAsync(folderPath);
            var recoveryStore = storage as IPracticeWriterRecoveryStorage;
            var existingFileId = recoveryStore == null ? null :
                await recoveryStore.ResolveWriterIntentFileAsync(requestKey, null, practice.AppType, stopping);
            if (!practice.Topic.SchoolId.HasValue || !await PracticeWriterIntentJournal.BeginAsync(claim, token,
                practice.StudentId, practice.Topic.SchoolId.Value, practice.AppType, requestKey, null, null, stopping, existingFileId,
                practice.WorkspaceOpenId)) return null;
            var (file, permissionId) = await storage.CreatePracticeFileOnceAsync(requestKey, claim.TemplateFileId, claim.FileName,
                PracticeWorkspaceService.MapWorkspaceAppToDocType(practice.AppType), claim.StudentEmail, folderId);
            await PracticeWriterIntentJournal.ObserveAsync(claim, file.CloudFileId, permissionId, stopping);
            int durationMins = practice.Topic.DefaultDurationMinutes > 0 ? practice.Topic.DefaultDurationMinutes : 45;

            return async (db, ct) =>
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practice.Id);
                var tracked = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == practice.Id, ct);
                if (tracked == null || !tracked.IsPreparingFile || tracked.StudentId != practice.StudentId ||
                    tracked.TopicId != practice.TopicId || tracked.AppType != practice.AppType ||
                    tracked.WorkspaceOpenId != practice.WorkspaceOpenId ||
                    tracked.Topic?.SchoolId != practice.Topic.SchoolId ||
                    await PracticeClosureIntent.HasActiveAsync(db, tracked.Id, ct))
                    return false; // never attach an old grant to a different scope
                if (tracked.Topic?.IsPublished != true || !await PracticeStudentStillAuthorizedAsync(db, tracked, ct))
                    PracticeWorkspaceService.MarkPracticeClosed(tracked, DateTime.Now, submitted: false);
                if (StorePracticeFile(tracked, file, permissionId, durationMins, DateTime.Now))
                    await EnqueueAsync(db, PracticeDriveJobKind.LockPracticeFile, tracked.Id);
                return false;
            };
        }

        /// <summary>
        /// Lưu tệp đã tạo vào bài thực hành; thời gian làm bài tính từ lúc tệp sẵn sàng.
        /// Trả về true khi bài đã đóng/chấm trong lúc chờ, nên phải khóa tệp vừa tạo.
        /// </summary>
        internal static bool StorePracticeFile(StudentPractice practice, CloudFileMetadata file, string permissionId, int durationMins,
            DateTime now)
        {
            practice.CloudFileId = file.CloudFileId;
            practice.FileUrl = file.EmbedEditUrl ?? file.WebViewLink;
            practice.EmbedUrl = file.EmbedPreviewUrl ?? file.WebViewLink;
            practice.PermissionId = permissionId;
            bool open = practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.Status == PracticeStatus.InProgress;
            if (open)
                practice.EditExpiresAt = now.AddMinutes(durationMins);
            return !open;
        }

        private static async Task<List<PracticeFolderSegment>> PracticeFolderPathAsync(ItExamDbContext db, StudentPractice practice,
            CancellationToken stopping)
        {
            var student = await db.Users.AsNoTracking().Where(u => u.Id == practice.StudentId)
                .Select(u => new { u.SchoolId }).FirstOrDefaultAsync(stopping);
            int? schoolId = student?.SchoolId;
            string schoolCode = schoolId.HasValue
                ? await db.Schools.AsNoTracking().Where(sc => sc.Id == schoolId.Value).Select(sc => sc.SchoolCode).FirstOrDefaultAsync(stopping)
                : null;
            var schoolClass = practice.ClassId.HasValue
                ? await db.Classes.AsNoTracking().Where(c => c.Id == practice.ClassId.Value)
                    .Select(c => new { c.ClassName, c.SchoolYear, c.Grade }).FirstOrDefaultAsync(stopping)
                : null;
            string schoolYear = PracticeFolderPaths.SchoolYearOf(schoolClass?.SchoolYear, practice.CreatedAt);
            return PracticeFolderPaths.ForPractice(schoolId, schoolCode, schoolYear, practice.Topic.Id, practice.Topic.Title,
                practice.ClassId, schoolClass?.ClassName, schoolClass?.Grade ?? practice.Topic.Grade);
        }

        // These grants run outside SQL transactions. The target is rechecked under its row lock before committing
        // readiness; closing exam jobs cannot be claimed until an in-progress reopen has finished.
        internal static Task<bool> ExamStudentStillAuthorizedAsync(ItExamDbContext db, ExamPracticeArtifact artifact, CancellationToken ct) =>
            db.Users.AsNoTracking().AnyAsync(u => u.Id == artifact.StudentId && u.IsActive && u.Role == UserRole.Student &&
                u.SchoolId.HasValue && u.SchoolId == artifact.Attempt.Exam.SchoolId, ct);

        internal static Task<bool> PracticeStudentStillAuthorizedAsync(ItExamDbContext db, StudentPractice practice, CancellationToken ct) =>
            db.Users.AsNoTracking().AnyAsync(u => u.Id == practice.StudentId && u.IsActive && u.Role == UserRole.Student &&
                u.SchoolId.HasValue && u.SchoolId == practice.Topic.SchoolId && u.ClassId.HasValue &&
                u.SchoolClass.Grade == practice.Topic.Grade && (!practice.ClassId.HasValue || u.ClassId == practice.ClassId), ct);

        private static async Task<ApplyResult> ReopenExamFileAsync(IPracticeFileStorage storage, Claim claim, Guid token, CancellationToken stopping)
        {
            ExamPracticeArtifact artifact;
            bool allowed;
            using (var db = OpenDb())
            {
                artifact = await db.ExamPracticeArtifacts.AsNoTracking().Include(a => a.Attempt.Exam)
                    .SingleOrDefaultAsync(a => a.Id == claim.TargetId, stopping);
                if (artifact == null || artifact.CloudFileId == null)
                    return null;
                allowed = CanReopenExam(artifact, DateTime.Now) &&
                    await ExamStudentStillAuthorizedAsync(db, artifact, stopping);
            }

            string permissionId = null;
            if (allowed && await PracticeWriterIntentJournal.BeginAsync(claim, token, artifact.StudentId, artifact.SchoolId,
                artifact.AppType, null, artifact.CloudFileId, artifact.PermissionId, stopping))
            {
                using (var window = new PracticeWriterGrantWindow(ct =>
                    PracticeWriterIntentJournal.ExamWriterWindowStillOpenAsync(claim, token, artifact.AttemptId, ct)))
                    permissionId = await storage.OpenPracticeFileAsync(artifact.CloudFileId, artifact.PermissionId, claim.StudentEmail);
                await PracticeWriterIntentJournal.ObserveAsync(claim, artifact.CloudFileId, permissionId, stopping);
            }

            return async (db, ct) =>
            {
                await ExamPracticeCaptureOutbox.LockAttemptAsync(db, artifact.AttemptId, ct);
                var current = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts)
                    .SingleOrDefaultAsync(a => a.Id == artifact.Id, ct);
                if (current == null || current.StudentId != artifact.StudentId || current.SchoolId != artifact.SchoolId ||
                    current.AttemptId != artifact.AttemptId || current.AppType != artifact.AppType ||
                    current.Attempt.StudentId != artifact.StudentId ||
                    (current.Attempt.Exam.SchoolId.HasValue && current.Attempt.Exam.SchoolId.Value != artifact.SchoolId) ||
                    !string.Equals(current.CloudFileId, artifact.CloudFileId, StringComparison.Ordinal))
                    return false; // journal owns reconciliation of the earlier file
                if (permissionId != null)
                    current.PermissionId = permissionId;
                bool authorized = ExamWorkflowService.HasResolvedExpirySchool(current.Attempt) &&
                    await ExamStudentStillAuthorizedAsync(db, current, ct);
                if (permissionId != null && authorized && CanReopenExam(current, DateTime.UtcNow.ToLocalTime()))
                {
                    current.UpdatedAt = DateTime.Now;
                    claim.KeepCompleted = true;
                    return false;
                }
                current.EditUrl = null;
                // A new grant may have been issued while the student submitted. Invalidate the previous lock
                // and let the existing capture worker lock/verify against the unchanged submission cutoff.
                if (permissionId != null)
                    current.DriveLockedAt = null;
                bool capture = ExamPracticeCaptureOutbox.IsSubmitted(current.Attempt.Status) &&
                    !current.Attempt.VoidedAtUtc.HasValue && current.CapturedAt == null;
                return await ExamPracticeCaptureOutbox.EnqueueAsync(db, current, current.Attempt.SubmitTime,
                    current.Attempt.ExpiresAt, capture, retryFailed: true);
            };
        }

        private static async Task<ApplyResult> ReopenPracticeFileAsync(IPracticeFileStorage storage, Claim claim, Guid token, CancellationToken stopping)
        {
            StudentPractice practice;
            bool allowed;
            using (var db = OpenDb())
            {
                practice = await db.StudentPractices.AsNoTracking().Include(p => p.Topic)
                    .SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
                if (practice == null || practice.Topic == null || string.IsNullOrEmpty(practice.CloudFileId))
                    return null;
                allowed = CanResumePractice(practice, DateTime.Now) && practice.Topic.IsPublished &&
                    await PracticeStudentStillAuthorizedAsync(db, practice, stopping);
            }

            string permissionId = null;
            if (allowed && practice.Topic.SchoolId.HasValue && await PracticeWriterIntentJournal.BeginAsync(claim, token,
                practice.StudentId, practice.Topic.SchoolId.Value, practice.AppType, null, practice.CloudFileId, practice.PermissionId, stopping,
                expectedPracticeOpenGeneration: practice.WorkspaceOpenId))
            {
                permissionId = await storage.OpenPracticeFileAsync(practice.CloudFileId, practice.PermissionId, claim.StudentEmail);
                await PracticeWriterIntentJournal.ObserveAsync(claim, practice.CloudFileId, permissionId, stopping);
            }
            int duration = practice.Topic.DefaultDurationMinutes > 0 ? practice.Topic.DefaultDurationMinutes : 45;

            return async (db, ct) =>
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practice.Id);
                var current = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == practice.Id, ct);
                if (current == null || current.StudentId != practice.StudentId || current.TopicId != practice.TopicId ||
                    current.AppType != practice.AppType || current.Topic?.SchoolId != practice.Topic.SchoolId ||
                    current.WorkspaceOpenId != practice.WorkspaceOpenId ||
                    !string.Equals(current.CloudFileId, practice.CloudFileId, StringComparison.Ordinal) ||
                    await PracticeClosureIntent.HasActiveAsync(db, current.Id, ct))
                    return false; // old remote writer must not change a newly scoped target
                if (permissionId != null)
                    current.PermissionId = permissionId;
                var now = DateTime.Now;
                bool stillAuthorized = current.Topic?.IsPublished == true &&
                    await PracticeStudentStillAuthorizedAsync(db, current, ct);
                if (permissionId != null && CanResumePractice(current, now) && stillAuthorized)
                {
                    if (current.AccessMode != WorkspaceAccessMode.AnyoneCanEdit || !current.EditExpiresAt.HasValue)
                        current.EditExpiresAt = now.AddMinutes(duration);
                    current.AccessMode = WorkspaceAccessMode.AnyoneCanEdit;
                    current.Status = PracticeStatus.InProgress;
                    claim.KeepCompleted = true;
                }
                else if (permissionId != null || current.EditExpiresAt <= now || !stillAuthorized)
                {
                    // If scope changed during the grant, pause the practice before handing it to the lock job.
                    if (!stillAuthorized && current.Status == PracticeStatus.InProgress)
                        PracticeWorkspaceService.MarkPracticeClosed(current, now, submitted: false);
                    await EnqueueExpiryLockAsync(db, current.Id);
                }
                return false;
            };
        }

        private static async Task<ApplyResult> LockPracticeFileAsync(IPracticeFileStorage storage, Claim claim, CancellationToken stopping)
        {
            StudentPractice practice;
            using (var db = OpenDb())
            {
                practice = await db.StudentPractices.AsNoTracking().SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
                if (await PracticeClosureIntent.HasActiveAsync(db, claim.TargetId, stopping)) return null;
            }
            if (practice == null || practice.IsPreparingFile || !practice.UsesPrivateStorage ||
                (practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && !(practice.EditExpiresAt <= DateTime.Now)))
                return null;

            if (IsReadyToShare(practice))
            {
                await PracticeWorkspaceService.PublishSubmittedFileAsync(storage, practice);
                return null;
            }
            if (claim.JobKind == PracticeDriveJobKind.ShareSubmittedPracticeFile)
                return null;

            await storage.SetPracticeFileEditableAsync(practice.CloudFileId, practice.PermissionId, editable: false);

            return async (db, ct) =>
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practice.Id);
                if (await PracticeClosureIntent.HasActiveAsync(db, practice.Id, ct)) return false;
                var tracked = await db.StudentPractices.FindAsync(ct, practice.Id);
                if (FinalizeExpiryLock(tracked, DateTime.Now))
                    await EnqueueAsync(db, PracticeDriveJobKind.ShareSubmittedPracticeFile, tracked.Id);
                if (tracked != null)
                    await CancelPendingAsync(db, PracticeDriveJobKind.ReopenPracticeFile, tracked.Id);
                return false;
            };
        }

        internal static bool FinalizeExpiryLock(StudentPractice practice, DateTime now)
        {
            if (practice?.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.EditExpiresAt <= now)
                PracticeWorkspaceService.MarkPracticeClosed(practice, now, submitted: true);

            return IsReadyToShare(practice);
        }

        private static bool IsReadyToShare(StudentPractice practice) =>
            practice?.AccessMode == WorkspaceAccessMode.AnyoneViewOnly &&
            (practice.Status == PracticeStatus.Submitted || practice.Status == PracticeStatus.Reviewed || practice.Status == PracticeStatus.Graded);

        private static async Task<bool> RenewLeaseOnceAsync(int jobId, Guid token, CancellationToken stopping)
        {
            using (var db = OpenDb())
            {
                return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.PracticeDriveJobs SET LeaseUntilUtc=DATEADD(second, @p2, SYSUTCDATETIME())
WHERE Id=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc > SYSUTCDATETIME();", stopping, jobId, token, LeaseSeconds) == 1;
            }
        }

        private static async Task RenewLeaseAsync(int jobId, Guid token, CancellationToken stopping, CancellationTokenSource operation)
        {
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(LeaseSeconds / 4), stopping);
                    if (!await RenewLeaseOnceAsync(jobId, token, stopping))
                    {
                        operation.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                operation.Cancel();
                Trace.TraceWarning("Practice Drive lease renewal failed: jobId={0}; exception={1}", jobId, ex.GetType().Name);
            }
        }

        private static async Task<bool> FenceUnacknowledgedWriterAsync(ItExamDbContext db, Claim claim, int recorded,
            CancellationToken stopping)
        {
            bool exam = claim.JobKind == PracticeDriveJobKind.CreateExamFile || claim.JobKind == PracticeDriveJobKind.ReopenExamFile;
            if (exam)
            {
                var artifact = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts)
                    .SingleOrDefaultAsync(a => a.Id == claim.TargetId, stopping);
                if (artifact == null || artifact.StudentId != claim.WriterScopeStudentId ||
                    artifact.SchoolId != claim.WriterScopeSchoolId || artifact.Attempt.StudentId != claim.WriterScopeStudentId ||
                    !string.Equals(artifact.CloudFileId, claim.WriterObservedFileId, StringComparison.Ordinal) ||
                    !string.Equals(artifact.PermissionId, claim.WriterObservedPermissionId, StringComparison.Ordinal))
                    return false; // old observed file belongs to its journal, not this target
                if (artifact.EditUrl == null) return false; // late/closed apply already queued containment
                if (recorded == 1 && CanIssueExamWriter(artifact.Attempt, DateTime.UtcNow.ToLocalTime())) return false;
                artifact.EditUrl = null;
                artifact.DriveLockedAt = null;
                await PracticeWriterIntentJournal.RevokeUncommittedAckAsync(db, claim.WriterGeneration.Value, stopping);
                bool capture = ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact);
                bool wake = await ExamPracticeCaptureOutbox.EnqueueAsync(db, artifact, artifact.Attempt.SubmitTime,
                    artifact.Attempt.ExpiresAt, capture, retryFailed: true);
                await db.SaveChangesAsync(stopping);
                return wake;
            }
            var practice = await db.StudentPractices.Include(p => p.Topic).SingleOrDefaultAsync(p => p.Id == claim.TargetId, stopping);
            if (await PracticeClosureIntent.HasActiveAsync(db, claim.TargetId, stopping)) return false;
            if (practice == null || practice.StudentId != claim.WriterScopeStudentId || practice.Topic?.SchoolId != claim.WriterScopeSchoolId ||
                !string.Equals(practice.CloudFileId, claim.WriterObservedFileId, StringComparison.Ordinal) ||
                !string.Equals(practice.PermissionId, claim.WriterObservedPermissionId, StringComparison.Ordinal) ||
                practice.AccessMode != WorkspaceAccessMode.AnyoneCanEdit) return false;
            if (recorded == 1 && practice.EditExpiresAt > DateTime.UtcNow.ToLocalTime()) return false;
            if (!(practice.EditExpiresAt <= DateTime.UtcNow.ToLocalTime()))
                PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.UtcNow.ToLocalTime(), submitted: false);
            await PracticeWriterIntentJournal.RevokeUncommittedAckAsync(db, claim.WriterGeneration.Value, stopping);
            await EnqueueExpiryLockAsync(db, practice.Id);
            await db.SaveChangesAsync(stopping);
            return false;
        }

        private static async Task CompleteAsync(Claim claim, Guid token, ApplyResult apply, string error, bool permanent,
            CancellationToken stopping)
        {
            bool wakeExamWorker = false;
            bool failed = false;
            using (var db = OpenDb())
            using (var transaction = db.Database.BeginTransaction())
            {
                if (error == null && apply != null)
                    wakeExamWorker = await apply(db, stopping);

                int? owned = await db.Database.SqlQuery<int?>(@"
SELECT Id FROM dbo.PracticeDriveJobs WITH (UPDLOCK)
WHERE Id=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc > SYSUTCDATETIME();", claim.Id, token).SingleOrDefaultAsync(stopping);
                if (!owned.HasValue)
                    return;

                var job = await db.PracticeDriveJobs.FindAsync(stopping, claim.Id);
                if (error == null)
                {
                    if (claim.KeepCompleted)
                    {
                        job.LeaseToken = null;
                        job.LeaseUntilUtc = null;
                        job.AvailableAtUtc = null;
                        job.FailedAtUtc = null;
                        job.LastError = null;
                    }
                    else
                        db.PracticeDriveJobs.Remove(job);
                }
                else
                {
                    job.LeaseToken = null;
                    job.LeaseUntilUtc = null;
                    failed = ScheduleFailure(job, claim.Attempts, DateTime.UtcNow, error, permanent);
                }

                await db.SaveChangesAsync(stopping);
                if (error == null && apply != null && claim.WriterGeneration.HasValue)
                {
                    int recorded = await PracticeWriterIntentJournal.RecordOpenAckAsync(db, claim.WriterGeneration, stopping);
                    // If the final exact scoped ACK CAS fails, or SQL work crossed the cutoff,
                    // never commit an unacknowledged new editor. Only the known same observed
                    // file may retain its pointer with closure queued in this transaction.
                    wakeExamWorker |= await FenceUnacknowledgedWriterAsync(db, claim, recorded, stopping);
                }
                transaction.Commit();
            }
            if (failed)
                Trace.TraceError("Practice Drive job exhausted retries: jobId={0}; kind={1}; targetId={2}",
                    claim.Id, claim.JobKind, claim.TargetId);
            if (wakeExamWorker)
                ExamPracticeCaptureWorker.Wake();
        }
    }

    /// <summary>
    /// Worker nền của PracticeDriveQueue: đánh thức mỗi 5 giây và ngay khi có việc mới; nhiều tiến trình IIS chạy cùng lúc
    /// vẫn an toàn nhờ khóa thuê (lease) trên từng dòng việc.
    /// </summary>
    internal sealed class PracticeDriveQueueWorker : IRegisteredObject
    {
        private const int Parallelism = 4;
        private static int _running;
        private static int _started;
        private static DateTime _nextSweepUtc;
        private static DateTime _nextJournalCollectUtc;
        private readonly Timer _timer;

        private PracticeDriveQueueWorker()
        {
            _timer = new Timer(_ => Wake(), null, Timeout.Infinite, Timeout.Infinite);
            HostingEnvironment.RegisterObject(this);
            _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }

        internal static void Start()
        {
            if (QaIsolation.Enabled) return;
            if (HostingEnvironment.IsHosted && Interlocked.Exchange(ref _started, 1) == 0)
                _ = new PracticeDriveQueueWorker();
        }

        public void Stop(bool immediate)
        {
            _timer.Dispose();
            HostingEnvironment.UnregisterObject(this);
        }

        internal static void Wake()
        {
            if (QaIsolation.Enabled) return;
            if (!HostingEnvironment.IsHosted || Interlocked.Exchange(ref _running, 1) != 0)
                return;
            try
            {
                HostingEnvironment.QueueBackgroundWorkItem(RunAsync);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _running, 0);
                Trace.TraceWarning("Practice Drive queue wake failed: {0}", ex.GetType().Name);
            }
        }

        private static async Task RunAsync(CancellationToken stopping)
        {
            try
            {
                if (QaIsolation.Enabled) return;
                if (DateTime.UtcNow >= _nextSweepUtc)
                {
                    _nextSweepUtc = DateTime.UtcNow.AddSeconds(15);
                    await PracticeDriveQueue.SweepExpiredPracticesAsync(stopping);
                }
                var storage = new GoogleDriveStorageProvider();
                var folders = new SqlPracticeFolderStore();
                // Separate bounded recovery pass alongside normal queue lanes; unresolved intent
                // cannot block healthy jobs while Drive is slow.
                if (DateTime.UtcNow >= _nextJournalCollectUtc)
                {
                    _nextJournalCollectUtc = DateTime.UtcNow.AddMinutes(15);
                    await PracticeWriterIntentJournal.CollectAsync(stopping);
                    await PracticeClosureIntent.CollectAsync(PracticeDriveQueue.OpenDb, stopping);
                    await PracticeGradeIntent.CollectAsync(PracticeDriveQueue.OpenDb, stopping);
                }
                var recovery = PracticeWriterIntentJournal.ProcessRecoveryAsync(storage, stopping);
                var closure = PracticeClosureIntent.ProcessNextAsync(PracticeDriveQueue.OpenDb, storage, null, stopping);
                var grade = PracticeGradeIntent.ProcessNextAsync(PracticeDriveQueue.OpenDb, storage, stopping);
                var normal = Task.WhenAll(Enumerable.Range(0, Parallelism).Select(async _ =>
                {
                    for (int i = 0; i < 10 && !stopping.IsCancellationRequested; i++)
                    {
                        if (!await PracticeDriveQueue.ProcessNextAsync(storage, folders, stopping))
                            break;
                    }
                }));
                await Task.WhenAll(recovery, closure, grade, normal);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Trace.TraceError("Practice Drive queue worker failed: {0}", ex.GetType().Name);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }
    }
}
