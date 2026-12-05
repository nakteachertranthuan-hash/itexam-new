using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        Task<model_Result<ExamPracticeWorkspaceViewModel>> UploadDrawingAsync(int attemptId, int questionId, byte[] content);
        Task LockAttemptArtifactsAsync(int attemptId);
        Task CaptureAttemptArtifactsAsync(int attemptId);
        Task RevalidateCapturedOriginalAsync(ExamPracticeArtifactSummary artifact, DateTime cutoff);
        Task<bool> RecheckDriveArtifactAsync(ExamPracticeArtifact artifact, DateTime? submitTime, DateTime expiresAt);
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

        private async Task<string> ExamFolderAsync(OpenPracticeContext context, UserSessionModel student)
        {
            string schoolCode = await _db.Schools.AsNoTracking().Where(sc => sc.Id == context.SchoolId)
                .Select(sc => sc.SchoolCode).FirstOrDefaultAsync();
            int? classId = context.ClassId ?? student.ClassId;
            var schoolClass = classId.HasValue
                ? await _db.Classes.AsNoTracking().Where(c => c.Id == classId.Value)
                    .Select(c => new { c.ClassName, c.SchoolYear }).FirstOrDefaultAsync()
                : null;
            string schoolYear = PracticeFolderPaths.SchoolYearOf(schoolClass?.SchoolYear, context.AttemptStartedAt);
            return await _folders.ResolveAsync(PracticeFolderPaths.ForExam(context.SchoolId, schoolCode, schoolYear,
                context.ExamId, context.ExamTitle, classId, schoolClass?.ClassName ?? student.ClassName, student.Grade));
        }

        public async Task<model_Result<ExamPracticeWorkspaceViewModel>> OpenWorkspaceAsync(int attemptId, int questionId)
        {
            var verify = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verify.IsSuccess)
                return model_Result<ExamPracticeWorkspaceViewModel>.SessionFail(verify.VerifyStatus, verify.Message);
            var student = verify.Data;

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
                if (DateTime.Now >= context.ExpiresAt || (artifact != null && string.IsNullOrWhiteSpace(artifact.EditUrl)))
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);

                string studentEmail = await PracticeWorkspaceService.FindOptionalGoogleEmailAsync(_db, student);
                if (artifact != null)
                {
                    artifact.PermissionId = await _storage.OpenPracticeFileAsync(artifact.CloudFileId, artifact.PermissionId, studentEmail);
                    if (DateTime.Now >= context.ExpiresAt)
                    {
                        await LockDriveArtifactAsync(_storage, artifact);
                    }
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                    if (artifact.EditUrl == null)
                        return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);
                    return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                        Workspace(questionId, context.Options.AppType, artifact.EditUrl, null));
                }

                string fileName = $"[Thi #{attemptId}]_{student.FullName}_Cau{questionId}";
                int storageVersion = _storageVersion();
                string folderId = storageVersion == PracticeStorageVersions.V2 ? await ExamFolderAsync(context, student) : null;
                var (file, permissionId) = await _storage.CreatePracticeFileAsync(context.Options.TemplateFileId?.Trim(), fileName,
                    ExamPracticeRules.DocTypeFor(context.Options.AppType), studentEmail, folderId);
                string editUrl = file.EmbedEditUrl ?? file.WebViewLink;
                DateTime now = DateTime.Now;
                bool expired = now >= context.ExpiresAt;
                DateTime? driveLockedAt = null;
                if (expired)
                {
                    await _storage.SetPracticeFileEditableAsync(file.CloudFileId, permissionId, editable: false);
                    driveLockedAt = DateTime.Now;
                    editUrl = null;
                }
                _db.ExamPracticeArtifacts.Add(new ExamPracticeArtifact
                {
                    AttemptId = attemptId,
                    QuestionId = questionId,
                    SchoolId = context.SchoolId,
                    StudentId = student.UserId,
                    AppType = context.Options.AppType,
                    CloudFileId = file.CloudFileId,
                    PermissionId = permissionId,
                    EditUrl = editUrl,
                    DriveLockedAt = driveLockedAt,
                    StorageVersion = storageVersion,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                if (!expired)
                    MarkAnswer(context.Answer, "opened", now);
                await _db.SaveChangesAsync();
                transaction.Commit();
                if (expired)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(closedMessage);
                return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                    Workspace(questionId, context.Options.AppType, editUrl, null), "Đã mở tệp bài làm.");
            }
        }

        public async Task<model_Result<ExamPracticeWorkspaceViewModel>> UploadDrawingAsync(int attemptId, int questionId, byte[] content)
        {
            if (!ExamPracticeRules.IsPng(content))
                return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB).");

            var verify = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verify.IsSuccess)
                return model_Result<ExamPracticeWorkspaceViewModel>.SessionFail(verify.VerifyStatus, verify.Message);
            var student = verify.Data;

            using (var transaction = _db.Database.BeginTransaction())
            {
                var context = await LoadOpenPracticeAsync(attemptId, questionId, student);
                if (context.Error != null)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail(context.Error);
                if (context.Options.AppType != WorkspaceAppType.DrawIO)
                    return model_Result<ExamPracticeWorkspaceViewModel>.Fail("Câu này nộp bài trực tiếp trên tệp Google, không cần tải ảnh.");

                DateTime now = DateTime.Now;
                var artifact = await _db.ExamPracticeArtifacts
                    .FirstOrDefaultAsync(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                if (artifact == null)
                {
                    artifact = new ExamPracticeArtifact
                    {
                        AttemptId = attemptId,
                        QuestionId = questionId,
                        SchoolId = context.SchoolId,
                        StudentId = student.UserId,
                        AppType = WorkspaceAppType.DrawIO,
                        StorageVersion = _storageVersion(),
                        CreatedAt = now
                    };
                    _db.ExamPracticeArtifacts.Add(artifact);
                }

                string previousFileId = artifact.DrawingFileId;
                string createdFileId = null;
                if (artifact.StorageVersion == PracticeStorageVersions.V2)
                {
                    try
                    {
                        createdFileId = await PracticeDrawingFiles.SaveRevisionAsync(_storage, previousFileId,
                            () => ExamFolderAsync(context, student), $"[Thi #{attemptId}]_{student.FullName}_Cau{questionId}.png", content);
                        artifact.DrawingFileId = createdFileId;
                    }
                    catch (Exception)
                    {
                        return model_Result<ExamPracticeWorkspaceViewModel>.Fail(
                            "Chưa lưu được sơ đồ lên Google Drive. Hãy bấm lưu lại để thử lần nữa.");
                    }
                    artifact.Content = null;
                }
                else
                {
                    artifact.Content = content;
                }
                artifact.ContentType = "image/png";
                artifact.CapturedAt = now;
                artifact.CaptureError = null;
                artifact.UpdatedAt = now;
                MarkAnswer(context.Answer, "uploaded", now);
                try
                {
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (Exception) when (createdFileId != null)
                {
                    await PracticeDrawingFiles.DeleteQuietlyAsync(_storage, createdFileId);
                    throw;
                }
                if (createdFileId != null)
                    await PracticeDrawingFiles.DeleteQuietlyAsync(_storage, previousFileId);
                return model_Result<ExamPracticeWorkspaceViewModel>.Success(
                    Workspace(questionId, WorkspaceAppType.DrawIO, ExamPracticeRules.DrawIoEmbedUrl, now), "Đã nộp ảnh sơ đồ.");
            }
        }

        public async Task LockAttemptArtifactsAsync(int attemptId)
        {
            var artifacts = await DriveArtifacts(attemptId).Where(a => a.DriveLockedAt == null).ToListAsync();
            await LockDriveArtifactsAsync(_storage, artifacts);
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

        internal static async Task LockDriveArtifactAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact)
        {
            await storage.SetPracticeFileEditableAsync(artifact.CloudFileId, artifact.PermissionId, editable: false);
            artifact.DriveLockedAt = artifact.DriveLockedAt ?? DateTime.Now;
            artifact.EditUrl = null;
        }

        private IQueryable<ExamPracticeArtifact> DriveArtifacts(int attemptId)
        {
            return _db.ExamPracticeArtifacts.Where(a => a.AttemptId == attemptId &&
                a.AppType != WorkspaceAppType.DrawIO && a.CloudFileId != null);
        }

        /// <summary>
        /// Thu tệp Google sau khi lượt thi đã chốt điểm, thử khóa lại quyền sửa trước khi xác minh tệp.
        /// Lỗi được ghi vào CaptureError để giáo viên xem xét, không bao giờ làm thay đổi điểm.
        /// </summary>
        public async Task CaptureAttemptArtifactsAsync(int attemptId)
        {
            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync();
                var attempt = await _db.ExamAttempts.AsNoTracking().Where(a => a.Id == attemptId &&
                        (a.Status == ExamAttemptStatus.Submitted || a.Status == ExamAttemptStatus.TimeoutSubmitted))
                    .Select(a => new { a.SubmitTime, a.ExpiresAt }).FirstOrDefaultAsync();
                if (attempt == null)
                    return;
                var pending = await DriveArtifacts(attemptId).Where(a => a.CapturedAt == null).ToListAsync();
                foreach (var artifact in pending)
                    await CaptureArtifactAsync(_storage, artifact, attempt.SubmitTime, attempt.ExpiresAt, PracticeStorageSettings.AutoCapturePracticePdf);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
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
                // Đọc thời điểm sửa cuối sau khi đã khóa quyền sửa, nên mọi lần sửa muộn (kể cả trước một lần thu lại) đều bị phát hiện.
                string lateEdit = ExamPracticeRules.LateEditError(
                    await storage.GetPracticeFileModifiedUtcAsync(artifact.CloudFileId), cutoff);
                if (capturePdfSnapshot)
                {
                    using (var pdf = await storage.ExportPracticePdfAsync(artifact.CloudFileId, usesPrivateStorage: true))
                    using (var buffer = new MemoryStream())
                    {
                        await pdf.CopyToAsync(buffer);
                        artifact.Content = buffer.ToArray();
                    }
                    artifact.ContentType = "application/pdf";
                }
                artifact.CapturedAt = DateTime.Now;
                artifact.CaptureError = lateEdit;
            }
            catch (Exception ex)
            {
                artifact.CaptureError = ExamPracticeRules.Truncate("Không thu được bài làm: " + ex.Message, 500);
            }
            artifact.UpdatedAt = DateTime.Now;
        }

        public Task RevalidateCapturedOriginalAsync(ExamPracticeArtifactSummary artifact, DateTime cutoff)
        {
            return RevalidateCapturedOriginalAsync(_storage, artifact, cutoff);
        }

        public Task<bool> RecheckDriveArtifactAsync(ExamPracticeArtifact artifact, DateTime? submitTime, DateTime expiresAt)
        {
            return RecheckDriveArtifactAsync(_storage, artifact, submitTime, expiresAt);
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
                artifact.CaptureError = ExamPracticeRules.LateEditError(
                    await storage.GetPracticeFileModifiedUtcAsync(artifact.CloudFileId), cutoff);
                if (artifact.CaptureError != null)
                    return false;

                artifact.CapturedAt = DateTime.Now;
                artifact.Content = null;
                artifact.ContentType = null;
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

        internal static async Task RevalidateCapturedOriginalAsync(IPracticeFileStorage storage,
            ExamPracticeArtifactSummary artifact, DateTime cutoff)
        {
            if (artifact == null || !artifact.HasPrivateDriveFile || artifact.AppType == WorkspaceAppType.DrawIO ||
                !artifact.IsVerifiedOnTime)
                return;

            try
            {
                DateTime? modifiedUtc = await storage.GetPracticeFileModifiedUtcAsync(artifact.CloudFileId);
                string error = ExamPracticeRules.LateEditError(modifiedUtc, cutoff);
                if (modifiedUtc.HasValue)
                    artifact.CaptureError = error;
                else
                    artifact.OriginalVerificationError = error;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Exam practice verification failed: questionId={0}; exception={1}",
                    artifact.QuestionId, ex.GetType().Name);
                artifact.OriginalVerificationError = "Chưa thể xác minh thời điểm sửa cuối trên Google Drive. Vui lòng thử lại.";
            }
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

        private static void MarkAnswer(ExamAttemptAnswer answer, string state, DateTime now)
        {
            answer.StudentAnswerJson = JsonConvert.SerializeObject(new { practice = state });
            answer.UpdatedAt = now;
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
