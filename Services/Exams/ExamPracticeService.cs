using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;

namespace itexam_v2.Services.Exams
{
    public interface IExamPracticeService
    {
        Task<model_Result<ExamPracticeWorkspaceViewModel>> OpenWorkspaceAsync(int attemptId, int questionId);
        Task<model_Result<ExamPracticeWorkspaceViewModel>> UploadDrawingAsync(int attemptId, int questionId, byte[] content, Guid? requestId = null);
        Task<byte[]> DownloadDrawingAsync(string drawingFileId);
    }

    /// <summary>
    /// Bài làm thực hành trong lượt thi: mở tệp Drive riêng (Docs/Sheets/Slides), nhận ảnh PNG draw.io,
    /// và thu bản chụp bài làm khi nộp bài hoặc hết giờ. Không dùng chung dữ liệu với bài thực hành độc lập.
    /// </summary>
    public class ExamPracticeService : IExamPracticeService
    {
        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IPracticeFileStorage _storage;
        private readonly PracticeFolderResolver _folders;
        private readonly Func<int> _storageVersion;

        public ExamPracticeService(ItExamDbContext db, IAuthVerificationService authVerificationService, IPracticeFileStorage storage,
            IPracticeFolderStore folderStore = null, Func<int> storageVersion = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
            _folders = new PracticeFolderResolver(folderStore ?? new SqlPracticeFolderStore(), _storage);
            _storageVersion = storageVersion ?? (() => PracticeStorageSettings.CurrentVersion);
        }

        public Task<byte[]> DownloadDrawingAsync(string drawingFileId)
        {
            return _storage.DownloadPrivateImageAsync(drawingFileId);
        }

        private async Task<List<PracticeFolderSegment>> ExamFolderPathAsync(OpenPracticeContext context, UserSessionModel student)
        {
            string schoolCode = await _db.Schools.AsNoTracking().Where(sc => sc.Id == context.SchoolId)
                .Select(sc => sc.SchoolCode).FirstOrDefaultAsync();
            int? classId = context.ClassId ?? student.ClassId;
            var schoolClass = classId.HasValue
                ? await _db.Classes.AsNoTracking().Where(c => c.Id == classId.Value)
                    .Select(c => new { c.ClassName, c.SchoolYear }).FirstOrDefaultAsync()
                : null;
            string schoolYear = PracticeFolderPaths.SchoolYearOf(schoolClass?.SchoolYear, context.AttemptStartedAt);
            return PracticeFolderPaths.ForExam(context.SchoolId, schoolCode, schoolYear,
                context.ExamId, context.ExamTitle, classId, schoolClass?.ClassName ?? student.ClassName, student.Grade);
        }

        public async Task<model_Result<ExamPracticeWorkspaceViewModel>> OpenWorkspaceAsync(int attemptId, int questionId)
        {
            var verify = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verify.IsSuccess)
                return model_Result<ExamPracticeWorkspaceViewModel>.SessionFail(verify.VerifyStatus, verify.Message);
            var student = verify.Data;

            using (LoadMetrics.MeasureTransaction())
            using (var transaction = _db.Database.BeginTransaction())
            {
                var context = await LoadOpenPracticeAsync(attemptId, questionId, student);
                if (context.Error != null)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(context.Error);

                var artifact = await _db.ExamPracticeArtifacts
                    .Where(a => a.AttemptId == attemptId && a.QuestionId == questionId)
                    .FirstOrDefaultAsync();
                if (context.Options.AppType == WorkspaceAppType.DrawIO)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                        Workspace(questionId, WorkspaceAppType.DrawIO, ExamPracticeRules.DrawIoEmbedUrl, artifact?.CapturedAt));
                const string closedMessage = "Lượt làm bài đã kết thúc, không thể mở thêm phần thực hành.";
                if (DateTime.Now >= context.ExpiresAt)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);

                if (artifact != null && artifact.CloudFileId == null)
                {
                    var job = await PracticeDriveQueue.FindForUpdateAsync(_db, PracticeDriveJobKind.CreateExamFile, artifact.Id);
                    bool failed = job == null || job.FailedAtUtc.HasValue;
                    if (failed)
                    {
                        await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.CreateExamFile, artifact.Id,
                            context.Options.TemplateFileId?.Trim(), ExamFileName(attemptId, questionId, student),
                            await PracticeWorkspaceService.FindOptionalGoogleEmailAsync(_db, student));
                        await _db.SaveChangesAsync();
                    }
                    transaction.Commit();
                    PracticeDriveQueueWorker.Wake();
                    return failed && job != null
                        ? model_Result<ExamPracticeWorkspaceViewModel>.Fail(PracticeDriveQueue.FailedMessage)
                        : Preparing(questionId, context.Options.AppType);
                }

                if (artifact != null && string.IsNullOrWhiteSpace(artifact.EditUrl))
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);

                string studentEmail = await PracticeWorkspaceService.FindOptionalGoogleEmailAsync(_db, student);
                if (artifact != null)
                {
                    if (artifact.DriveLockedAt.HasValue)
                        return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);
                    var job = await PracticeDriveQueue.FindForUpdateAsync(_db, PracticeDriveJobKind.ReopenExamFile, artifact.Id);
                    if (PracticeDriveQueue.IsReopenCompleted(job))
                    {
                        _db.PracticeDriveJobs.Remove(job);
                        await _db.SaveChangesAsync();
                        transaction.Commit();
                        return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                            Workspace(questionId, context.Options.AppType, artifact.EditUrl, null));
                    }
                    bool failed = job?.FailedAtUtc.HasValue == true;
                    if (job == null || failed)
                    {
                        await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.ReopenExamFile, artifact.Id,
                            studentEmail: studentEmail);
                        await _db.SaveChangesAsync();
                    }
                    transaction.Commit();
                    PracticeDriveQueueWorker.Wake();
                    return failed ? model_Result<ExamPracticeWorkspaceViewModel>.Fail(PracticeDriveQueue.FailedMessage)
                        : Preparing(questionId, context.Options.AppType);
                }

                DateTime now = DateTime.Now;
                artifact = new ExamPracticeArtifact
                {
                    AttemptId = attemptId,
                    QuestionId = questionId,
                    SchoolId = context.SchoolId,
                    StudentId = student.UserId,
                    AppType = context.Options.AppType,
                    StorageVersion = _storageVersion(),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.ExamPracticeArtifacts.Add(artifact);
                MarkAnswer(context.Answer, "opened", now);
                await _db.SaveChangesAsync();
                await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.CreateExamFile, artifact.Id,
                    context.Options.TemplateFileId?.Trim(), ExamFileName(attemptId, questionId, student), studentEmail);
                await _db.SaveChangesAsync();
                transaction.Commit();
                PracticeDriveQueueWorker.Wake();
                return Preparing(questionId, context.Options.AppType);
            }
        }

        private static string ExamFileName(int attemptId, int questionId, UserSessionModel student) =>
            $"[Thi #{attemptId}]_{student.FullName}_Cau{questionId}";

        private static model_Result<ExamPracticeWorkspaceViewModel> Preparing(int questionId, WorkspaceAppType appType)
        {
            var workspace = Workspace(questionId, appType, null, null);
            workspace.Preparing = true;
            return model_Result<ExamPracticeWorkspaceViewModel>.Success(workspace, PracticeDriveQueue.PreparingMessage);
        }

        public async Task<model_Result<ExamPracticeWorkspaceViewModel>> UploadDrawingAsync(int attemptId, int questionId, byte[] content,
            Guid? requestId = null)
        {
            if (!ExamPracticeRules.IsPng(content))
                return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB).");

            var verify = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verify.IsSuccess)
                return model_Result<ExamPracticeWorkspaceViewModel>.SessionFail(verify.VerifyStatus, verify.Message);
            var student = verify.Data;
            if (student == null || !student.IsStudent)
                return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Chỉ học sinh mới làm được bài thực hành.");

            var uploadId = requestId ?? Guid.NewGuid();
            if (uploadId == Guid.Empty) return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Mã lưu ảnh không hợp lệ.");
            string digest = PracticeDrawingUploadOutbox.Digest(content);
            PracticeDrawingUploadOutbox.Receipt existing;
            try
            {
                existing = requestId.HasValue
                    ? await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId, PracticeDrawingUploadOutbox.ExamKind,
                        attemptId, questionId, student.UserId, digest) : null;
            }
            catch (InvalidOperationException)
            {
                return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Mã lưu ảnh không hợp lệ.");
            }
            if (existing != null)
                return await ProcessDrawingReceiptAsync(uploadId, attemptId, questionId, student.UserId, digest);

            using (var transaction = _db.Database.BeginTransaction())
            {
                var context = await LoadOpenPracticeAsync(attemptId, questionId, student);
                if (context.Error != null)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(context.Error);
                if (context.Options.AppType != WorkspaceAppType.DrawIO)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Câu này nộp bài trực tiếp trên tệp Google, không cần tải ảnh.");

                var artifact = await _db.ExamPracticeArtifacts
                    .FirstOrDefaultAsync(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                if (artifact != null && (artifact.StudentId != student.UserId || artifact.SchoolId != context.SchoolId ||
                    artifact.AppType != WorkspaceAppType.DrawIO))
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Không tìm thấy ảnh thuộc lượt làm bài của bạn.");

                int storageVersion = artifact?.StorageVersion ?? _storageVersion();
                if (storageVersion == PracticeStorageVersions.V2)
                {
                    if (!(_storage is IPracticeDrawingStagingStorage))
                        return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Chưa có dịch vụ lưu ảnh sơ đồ.");
                    var path = await ExamFolderPathAsync(context, student);
                    bool queued = await PracticeDrawingUploadOutbox.EnqueueAsync(_db, new PracticeDrawingUploadOutbox.Intent
                    {
                        RequestId = uploadId, TargetKind = PracticeDrawingUploadOutbox.ExamKind, TargetId = attemptId,
                        QuestionId = questionId, StudentId = student.UserId, SchoolId = context.SchoolId, ClassId = student.ClassId,
                        ExpectedFileId = artifact?.DrawingFileId, ExpectedAnswerRevision = context.Answer.AnswerRevision,
                        ExpectedExpiresAt = context.ExpiresAt, Payload = content, PayloadSha256 = digest,
                        FolderPathJson = JsonConvert.SerializeObject(path),
                        FileName = PracticeFolderPaths.Clean(ExamFileName(attemptId, questionId, student), "Drawing") + ".png"
                    });
                    if (!queued)
                        return model_Result<ExamPracticeWorkspaceViewModel>.Fail(PracticeDrawingUploadOutbox.BusyMessage);
                    transaction.Commit();
                }
                else
                {
                    DateTime now = DateTime.Now;
                    if (artifact == null)
                    {
                        artifact = new ExamPracticeArtifact
                        {
                            AttemptId = attemptId, QuestionId = questionId, SchoolId = context.SchoolId, StudentId = student.UserId,
                            AppType = WorkspaceAppType.DrawIO, StorageVersion = storageVersion, CreatedAt = now
                        };
                        _db.ExamPracticeArtifacts.Add(artifact);
                    }
                    artifact.Content = content;
                    artifact.ContentType = "image/png";
                    artifact.CapturedAt = now;
                    artifact.CaptureError = null;
                    artifact.UpdatedAt = now;
                    MarkAnswer(context.Answer, "uploaded", now);
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                    return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                        Workspace(questionId, WorkspaceAppType.DrawIO, ExamPracticeRules.DrawIoEmbedUrl, now), "Đã nộp ảnh sơ đồ.");
                }
            }
            return await ProcessDrawingReceiptAsync(uploadId, attemptId, questionId, student.UserId, digest);
        }

        private async Task<model_Result<ExamPracticeWorkspaceViewModel>> ProcessDrawingReceiptAsync(Guid uploadId,
            int attemptId, int questionId, int studentId, string digest)
        {
            var receipt = await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId, PracticeDrawingUploadOutbox.ExamKind,
                attemptId, questionId, studentId, digest);
            if (receipt != null && !receipt.Applied && !receipt.Rejected)
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    try { await PracticeDrawingUploadOutbox.ProcessNextAsync(PracticeDrawingUploadOutbox.OpenLike(_db), _storage,
                        _storage as IPracticeDrawingStagingStorage, _folders, uploadId, timeout.Token); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        await PracticeDrawingUploadOutbox.RecordClaimFailureAsync(_db, uploadId, studentId, ex);
                        System.Diagnostics.Trace.TraceWarning("Drawing request deferred: {0}", PracticeDrawingUploadOutbox.SafeFailureCategory("claim", ex));
                    }
                }
                PracticeDrawingUploadWorker.Wake();
                receipt = await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId, PracticeDrawingUploadOutbox.ExamKind,
                    attemptId, questionId, studentId, digest);
            }
            return receipt?.Applied == true
                ? model_Result<ExamPracticeWorkspaceViewModel>.Success(
                    Workspace(questionId, WorkspaceAppType.DrawIO, ExamPracticeRules.DrawIoEmbedUrl, receipt.AppliedAtLegacyLocal), "Đã nộp ảnh sơ đồ.")
                : model_Result<ExamPracticeWorkspaceViewModel>.Fail(receipt?.Rejected == true
                    ? PracticeDrawingUploadOutbox.RejectedMessage : PracticeDrawingUploadOutbox.PendingMessage);
        }

        internal static async Task LockDriveArtifactsAsync(IPracticeFileStorage storage, IEnumerable<ExamPracticeArtifact> artifacts)
        {
            foreach (var artifact in artifacts)
            {
                try
                {
                    await LockDriveArtifactAsync(storage, artifact);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Exam practice lock failed before grading: attemptId={0}; questionId={1}; exception={2}",
                        artifact.AttemptId, artifact.QuestionId, ex.GetType().Name);
                }
            }
        }

        internal static Task PublishSubmittedArtifactAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact) =>
            storage.SetSubmittedPracticeViewerAsync(
                artifact.AppType == WorkspaceAppType.DrawIO ? artifact.DrawingFileId : artifact.CloudFileId,
                artifact.PermissionId, artifact.AppType);

        internal static async Task TryPublishSubmittedArtifactAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact)
        {
            // V1 drawing content is in SQL, not a Drive file.
            if (artifact.AppType == WorkspaceAppType.DrawIO && string.IsNullOrWhiteSpace(artifact.DrawingFileId))
                return;

            artifact.SubmittedViewerVerifiedAtUtc = null;
            try
            {
                await PublishSubmittedArtifactAsync(storage, artifact);
                // Provider success includes an effective ACL + owner content restriction readback, not
                // simply a permissions.create/update response. Capture evidence remains independent.
                artifact.SubmittedViewerVerifiedAtUtc = DateTime.UtcNow;
                artifact.SubmittedViewerError = null;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                artifact.SubmittedViewerError = DriveBusyException.IsBusy(ex)
                    ? DriveBusyException.UserMessage : "Chưa xác minh được quyền chỉ xem Google Drive. Có thể thử lại.";
                Trace.TraceWarning("Submitted exam practice sharing failed: attemptId={0}; questionId={1}; exception={2}",
                    artifact.AttemptId, artifact.QuestionId, ex.GetType().Name);
            }
        }

        internal static async Task LockDriveArtifactAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact)
        {
            await storage.SetPracticeFileEditableAsync(artifact.CloudFileId, artifact.PermissionId, editable: false);
            artifact.DriveLockedAt = artifact.DriveLockedAt ?? DateTime.Now;
            artifact.EditUrl = null;
        }

        internal static async Task CaptureArtifactAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact,
            DateTime? submitTime, DateTime expiresAt,
            bool capturePdfSnapshot = false)
        {
            try
            {
                if (!artifact.DriveLockedAt.HasValue)
                    await LockDriveArtifactAsync(storage, artifact);
                DateTime cutoff = ExamPracticeRules.SubmissionCutoff(submitTime, expiresAt, artifact.DriveLockedAt,
                    recordedCutoff: artifact.DriveVerificationCutoff);
                var verification = await storage.VerifyPracticeFileAsync(artifact.CloudFileId, cutoff);
                StoreDriveVerification(artifact, verification);
                artifact.CapturedAt = DateTime.Now;
                if (artifact.DriveVerifiedAtUtc.HasValue)
                {
                    await TryPublishSubmittedArtifactAsync(storage, artifact);
                    if (capturePdfSnapshot)
                        await CapturePdfArchiveAsync(storage, artifact);
                }
            }
            catch (Exception ex)
            {
                artifact.CaptureError = ExamPracticeRules.Truncate(SafeErrors.PublicMessage(ex, "ExamPractice.Capture", "Không thu được bài làm. Vui lòng thử lại."), 500);
            }
            artifact.UpdatedAt = DateTime.Now;
        }

        internal static async Task CapturePdfArchiveAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact)
        {
            try
            {
                using (var pdf = await storage.ExportPracticePdfAsync(artifact.CloudFileId, usesPrivateStorage: true))
                using (var buffer = new MemoryStream())
                {
                    await pdf.CopyToAsync(buffer);
                    artifact.Content = buffer.ToArray();
                }
                artifact.ContentType = "application/pdf";
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Exam practice PDF archive failed: questionId={0}; exception={1}",
                    artifact.QuestionId, ex.GetType().Name);
            }
        }

        internal static async Task<bool> RecheckDriveArtifactAsync(IPracticeFileStorage storage,
            ExamPracticeArtifact artifact, DateTime? submitTime, DateTime expiresAt)
        {
            DateTime cutoff = ExamPracticeRules.SubmissionCutoff(submitTime, expiresAt,
                artifact.DriveLockedAt, artifact.CapturedAt, artifact.DriveVerificationCutoff);
            artifact.DriveVerificationCutoff = cutoff;
            try
            {
                await LockDriveArtifactAsync(storage, artifact);
                StoreDriveVerification(artifact, await storage.VerifyPracticeFileAsync(artifact.CloudFileId, cutoff));
                if (artifact.CaptureError != null)
                    return false;

                artifact.CapturedAt = artifact.CapturedAt ?? DateTime.Now;
                await TryPublishSubmittedArtifactAsync(storage, artifact);
                return true;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Exam practice recheck failed: questionId={0}; exception={1}",
                    artifact.QuestionId, ex.GetType().Name);
                artifact.CaptureError = "Chưa thể khóa hoặc xác minh bài làm trên Google Drive. Vui lòng thử lại.";
                return false;
            }
            finally
            {
                artifact.UpdatedAt = DateTime.Now;
            }
        }

        internal static void StoreDriveVerification(ExamPracticeArtifact artifact, PracticeFileVerification verification)
        {
            string error = verification.Error;
            if (error == null && !verification.ModifiedUtc.HasValue)
                error = "Không xác minh được lịch sử chỉnh sửa của tệp.";
            artifact.CaptureError = ExamPracticeRules.Truncate(error, 500);
            artifact.DriveVerifiedAtUtc = error == null ? DateTime.UtcNow : (DateTime?)null;
            artifact.DriveVerifiedModifiedUtc = error == null ? verification.ModifiedUtc : null;
            artifact.DriveVerifiedRevisionId = error == null ? verification.RevisionId : null;
            if (error != null)
                artifact.SubmittedViewerVerifiedAtUtc = null;
        }

        private sealed class OpenPracticeContext
        {
            public string Error { get; set; }
            public int SchoolId { get; set; }
            public int ExamId { get; set; }
            public string ExamTitle { get; set; }
            public int? ClassId { get; set; }
            public DateTime AttemptStartedAt { get; set; }
            public DateTime ExpiresAt { get; set; }
            public ExamAttemptAnswer Answer { get; set; }
            public Models.QuestionPayloads.CloudPracticeOptionsPayload Options { get; set; }
        }

        private async Task<OpenPracticeContext> LoadOpenPracticeAsync(int attemptId, int questionId, UserSessionModel student)
        {
            if (student == null || !student.IsStudent)
                return new OpenPracticeContext { Error = "Chỉ học sinh mới làm được bài thực hành." };

            var lockedId = await ExamWorkflowService.LockStudentAttemptIdAsync(_db, attemptId, student.UserId);
            var attempt = !lockedId.HasValue ? null : await _db.ExamAttempts.Include(a => a.Exam)
                .FirstOrDefaultAsync(a => a.Id == lockedId);
            if (attempt == null || !attempt.Exam.SchoolId.HasValue || attempt.Exam.SchoolId != student.SchoolId)
                return new OpenPracticeContext { Error = "Không tìm thấy lượt làm bài của bạn." };
            if (!ExamWorkflowService.AcceptsAnswers(attempt, DateTime.Now))
                return new OpenPracticeContext { Error = "Lượt làm bài đã kết thúc, không thể làm thêm phần thực hành." };

            var answer = await _db.ExamAttemptAnswers.Include(a => a.Question)
                .FirstOrDefaultAsync(a => a.AttemptId == attemptId && a.QuestionId == questionId);
            var pinnedQuestion = ExamWorkflowService.PinnedQuestion(answer);
            if (pinnedQuestion == null || !ExamPracticeRules.IsPractice(pinnedQuestion.QuestionType) ||
                !CloudPracticeQuestionHelper.TryReadOptions(pinnedQuestion.OptionsJson, out var options))
                return new OpenPracticeContext { Error = "Câu hỏi thực hành không thuộc đề kiểm tra này." };

            return new OpenPracticeContext
            {
                SchoolId = attempt.Exam.SchoolId.Value,
                ExamId = attempt.ExamId,
                ExamTitle = attempt.Exam.Title,
                ClassId = attempt.ClassId,
                AttemptStartedAt = attempt.StartTime,
                ExpiresAt = attempt.ExpiresAt,
                Answer = answer,
                Options = options
            };
        }

        internal static void MarkAnswer(ExamAttemptAnswer answer, string state, DateTime now)
        {
            var payload = JsonConvert.SerializeObject(new { practice = state });
            if (!string.Equals(answer.StudentAnswerJson, payload, StringComparison.Ordinal))
            {
                answer.StudentAnswerJson = payload;
                answer.AnswerRevision++;
                answer.UpdatedAt = now;
            }
        }

        private static ExamPracticeWorkspaceViewModel Workspace(int questionId, WorkspaceAppType appType, string url, DateTime? uploadedAt)
        {
            return new ExamPracticeWorkspaceViewModel
            {
                QuestionId = questionId,
                AppType = appType,
                WorkspaceUrl = url,
                UploadedAt = uploadedAt
            };
        }
    }
}
