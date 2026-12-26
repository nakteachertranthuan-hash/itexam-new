using System;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Admin
{
    internal static class SubmittedPracticeRepair
    {
        private static readonly object Sync = new object();
        private static bool _running;
        private static string _status;

        internal static bool CanRepair(UserSessionModel user) => user?.IsAdmin == true && !user.SchoolId.HasValue;

        internal static string Status
        {
            get { lock (Sync) return _status; }
        }

        internal static void Start()
        {
            lock (Sync)
            {
                if (_running)
                    return;

                _running = true;
                _status = "Đang chuẩn bị kiểm tra tệp bài thực hành đã nộp…";
                try
                {
                    HostingEnvironment.QueueBackgroundWorkItem(RunAsync);
                }
                catch (InvalidOperationException)
                {
                    _running = false;
                    _status = "Không khởi động được tác vụ. Vui lòng thử lại.";
                }
            }
        }

        internal static IQueryable<StudentPractice> Candidates(IQueryable<StudentPractice> practices) =>
            practices.Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneViewOnly &&
                (p.Status == PracticeStatus.Submitted || p.Status == PracticeStatus.Reviewed || p.Status == PracticeStatus.Graded) &&
                (p.AppType == WorkspaceAppType.DrawIO ? p.DrawingFileId != null && p.DrawingFileId != "" :
                    p.CloudFileId != null && p.CloudFileId != ""));

        internal static IQueryable<ExamPracticeArtifact> ExamCandidates(IQueryable<ExamPracticeArtifact> artifacts) =>
            artifacts.Where(a => a.Attempt != null && a.Attempt.VoidedAtUtc == null &&
                (a.Attempt.Status == ExamAttemptStatus.Submitted || a.Attempt.Status == ExamAttemptStatus.TimeoutSubmitted) &&
                (a.AppType == WorkspaceAppType.DrawIO
                    ? a.CapturedAt != null && a.DrawingFileId != null && a.DrawingFileId != ""
                    : a.DriveLockedAt != null && a.EditUrl == null && a.DriveVerifiedAtUtc != null &&
                        (a.CaptureError == null || a.CaptureError == "") && a.CloudFileId != null && a.CloudFileId != ""));

        private static async Task RunAsync(CancellationToken stopping)
        {
            int done = 0, failed = 0;
            string outcome = "Đã hoàn tất.";
            try
            {
                var storage = new GoogleDriveStorageProvider();
                using (var db = new ItExamDbContext())
                {
                    void RecordProgress(bool success)
                    {
                        if (success) done++;
                        else failed++;
                        lock (Sync) _status = FormatStatus("Đang xử lý…", done, failed);
                    }

                    var practices = Candidates(db.StudentPractices.AsNoTracking());
                    await RepairAsync<StudentPractice>(practices.Select(p => (int?)p.Id),
                        (min, max) => practices.Where(p => p.Id <= max && (!min.HasValue || p.Id > min.Value)).OrderBy(p => p.Id),
                        p => p.Id, p => RepairStandaloneViewerAsync(storage, p, stopping),
                        "practiceId", RecordProgress, stopping);

                    var exams = ExamCandidates(db.ExamPracticeArtifacts.AsNoTracking());
                    await RepairAsync<ExamPracticeArtifact>(exams.Select(a => (int?)a.Id),
                        (min, max) => exams.Where(a => a.Id <= max && (!min.HasValue || a.Id > min.Value)).OrderBy(a => a.Id),
                        a => a.Id, a => RepairExamViewerAsync(storage, a, stopping),
                        "examArtifactId", RecordProgress, stopping);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                outcome = "Tác vụ bị dừng. Hãy chạy lại để kiểm tra các tệp còn lại.";
            }
            catch (Exception ex)
            {
                Trace.TraceError("Submitted practice repair stopped: exception={0}", ex.GetType().Name);
                outcome = "Tác vụ chưa hoàn tất. Vui lòng thử lại.";
            }
            finally
            {
                lock (Sync)
                {
                    _status = FormatStatus(outcome, done, failed);
                    _running = false;
                }
            }
        }

        private static async Task RepairStandaloneViewerAsync(IPracticeFileStorage storage, StudentPractice row, CancellationToken stopping)
        {
            async Task<bool> NoClosure(CancellationToken ct)
            {
                using (var db = new ItExamDbContext())
                    return !await PracticeClosureIntent.HasActiveAsync(db, row.Id, ct);
            }
            if (!await NoClosure(stopping)) throw new InvalidOperationException(PracticeClosurePolicy.PendingMessage);
            using (var window = new PracticeClosurePublicationWindow(NoClosure))
                await PracticeWorkspaceService.PublishSubmittedFileAsync(storage, row, allowPrivateDrawing: false);
            if (!await NoClosure(stopping)) throw new InvalidOperationException(PracticeClosurePolicy.PendingMessage);
        }

        private static async Task RepairExamViewerAsync(IPracticeFileStorage storage, ExamPracticeArtifact row, CancellationToken stopping)
        {
            // Repair is an explicit admin request, not an implicit migration or mass backfill. Drive
            // work stays outside SQL, then a fresh row/lease check prevents stale DB publication claims.
            if (!await ExamPracticeCaptureWorker.ScopeStillCurrentAsync(row, stopping))
                throw new InvalidOperationException(ExamPracticeCaptureWorker.ScopeHoldMessage);
            if (row.AppType == WorkspaceAppType.DrawIO)
                await ExamPracticeService.TryPublishSubmittedArtifactAsync(storage, row);
            else if (row.DriveVerificationCutoff.HasValue && ExamPracticeCaptureWorker.HasCaptureEvidence(row))
            {
                string error = await ExamPracticeCaptureWorker.ProcessDriveAsync(storage, row, capture: true, archivePdf: false,
                    stopping: stopping, publicationOnly: true,
                    verifyScope: ct => ExamPracticeCaptureWorker.ScopeStillCurrentAsync(row, ct));
                if (error == ExamPracticeCaptureWorker.ScopeHoldMessage)
                    throw new InvalidOperationException(error);
            }
            else
            {
                row.SubmittedViewerVerifiedAtUtc = null;
                row.SubmittedViewerError = "Cần xác minh lại phiên bản bài làm trước khi cấp quyền chỉ xem.";
            }
            using (var db = new ItExamDbContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                await ExamPracticeCaptureOutbox.LockAttemptAsync(db, row.AttemptId, stopping);
                var current = await ExamPracticeCaptureOutbox.IncludeScope(ExamCandidates(db.ExamPracticeArtifacts))
                    .SingleOrDefaultAsync(a => a.Id == row.Id, stopping);
                if (!ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(current) || current.CloudFileId != row.CloudFileId || current.DrawingFileId != row.DrawingFileId ||
                    current.DriveVerifiedAtUtc != row.DriveVerifiedAtUtc || current.CapturedAt != row.CapturedAt)
                    throw new InvalidOperationException("Bài làm đã thay đổi; cần xác minh lại.");
                await db.Database.SqlQuery<int>("SELECT ArtifactId FROM dbo.ExamPracticeCaptureJobs WITH (UPDLOCK, HOLDLOCK) WHERE ArtifactId=@p0",
                    row.Id).ToListAsync(stopping);
                var job = await db.ExamPracticeCaptureJobs.FindAsync(stopping, row.Id);
                if (job?.LeaseToken.HasValue == true)
                    throw new InvalidOperationException("Tác vụ đang được worker xử lý.");
                current.SubmittedViewerVerifiedAtUtc = row.SubmittedViewerVerifiedAtUtc;
                current.SubmittedViewerError = row.SubmittedViewerError;
                await db.SaveChangesAsync(stopping);
                transaction.Commit();
            }
            if (!row.SubmittedViewerVerifiedAtUtc.HasValue)
                throw new InvalidOperationException("Chưa xác minh được quyền chỉ xem Google Drive.");
        }

        private static async Task RepairAsync<T>(IQueryable<int?> ids,
            Func<int?, int, IQueryable<T>> page, Func<T, int> id, Func<T, Task> repair,
            string idLabel, Action<bool> recordProgress, CancellationToken stopping)
        {
            var lastCandidate = await ids.MaxAsync(stopping);
            int? cursor = null;
            while (lastCandidate.HasValue)
            {
                var batch = await page(cursor, lastCandidate.Value).Take(50).ToListAsync(stopping);
                if (batch.Count == 0)
                    break;
                foreach (var row in batch)
                {
                    stopping.ThrowIfCancellationRequested();
                    try
                    {
                        await repair(row);
                        recordProgress(true);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && stopping.IsCancellationRequested))
                    {
                        Trace.TraceWarning("Submitted practice repair failed: {0}={1}; exception={2}",
                            idLabel, id(row), ex.GetType().Name);
                        recordProgress(false);
                    }
                }
                cursor = id(batch[batch.Count - 1]);
            }
        }

        private static string FormatStatus(string outcome, int done, int failed) =>
            $"{outcome} Thành công: {done} · Thất bại: {failed}.";
    }
}
