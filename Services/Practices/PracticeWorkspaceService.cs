using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Practices;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace itexam_v2.Services.Practices
{
    public interface IPracticeWorkspaceService
    {
        Task<model_Result<bool>> UploadDrawingAsync(int practiceId, byte[] content, UserSessionModel currentUser, Guid? requestId = null);
        Task<model_Result<StudentPracticeImage>> GetDrawingAsync(int practiceId, UserSessionModel currentUser);
        Task<bool> HasDrawingAsync(int practiceId);
        Task<model_Result<StudentPractice>> StartOrResumePracticeAsync(int topicId, UserSessionModel currentUser);
        Task<model_Result<StudentPractice>> GetOpenedWorkspaceAsync(int topicId, UserSessionModel currentUser);
        Task<model_Result<bool>> GetPracticeFileStatusAsync(int practiceId, UserSessionModel currentUser);
        Task<model_Result<bool>> CloseAndDowngradePracticeAsync(int practiceId, UserSessionModel currentUser, bool markAsSubmitted = true,
            Guid? openedToken = null, Guid? requestId = null);
        Task<model_Result<StudentPractice>> GetPracticeForReviewAsync(int practiceId, UserSessionModel currentUser);
        Task<model_Result<Stream>> ExportPracticePdfAsync(int practiceId, UserSessionModel currentUser);
        Task<model_Result<object>> GradePracticeAsync(int? practiceId, string scoreRaw, string teacherFeedback, UserSessionModel currentUser);
        Task<model_Result<List<PracticeTopicListItemViewModel>>> GetPracticeTopicsForManageAsync(PracticeTopicFilterInputModel filter, UserSessionModel currentUser);
        Task<model_Result<PracticeTopicUpsertViewModel>> GetPracticeTopicDetailAsync(int topicId, UserSessionModel currentUser);
        Task<model_Result<int>> SavePracticeTopicAsync(PracticeTopicUpsertViewModel model, UserSessionModel currentUser,
            Stream instructionFile = null, string instructionFileName = null, Stream templateFile = null, string templateFileName = null);
        Task<Stream> OpenInstructionPdfAsync(int topicId, UserSessionModel currentUser);
        Task<model_Result<bool>> DeletePracticeTopicAsync(int topicId, UserSessionModel currentUser);
    }

    internal enum DrawingCloseAction
    {
        Apply,
        Ignore,
        Refuse
    }

    public class PracticeWorkspaceService : IPracticeWorkspaceService
    {
        private readonly ItExamDbContext _db;
        private readonly IPracticeFileStorage _cloudProvider;
        private readonly IAccessScopeService _accessScope;
        private readonly PracticeFolderResolver _folders;
        private readonly IPracticeInstructionStorage _instructionStorage;
        private readonly Func<int> _storageVersion;

        public PracticeWorkspaceService(ItExamDbContext db, IPracticeFileStorage cloudProvider, IAccessScopeService accessScope = null,
            IPracticeFolderStore folderStore = null, Func<int> storageVersion = null, IPracticeInstructionStorage instructionStorage = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _cloudProvider = cloudProvider ?? throw new ArgumentNullException(nameof(cloudProvider));
            _accessScope = accessScope ?? new AccessScopeService(_db);
            _folders = new PracticeFolderResolver(folderStore ?? new SqlPracticeFolderStore(), _cloudProvider);
            _instructionStorage = instructionStorage ?? cloudProvider as IPracticeInstructionStorage;
            _storageVersion = storageVersion ?? (() => PracticeStorageSettings.CurrentVersion);
        }

        private async Task<List<PracticeFolderSegment>> PracticeFolderPathAsync(PracticeTopic topic, int? classId, UserSessionModel student, DateTime recordCreatedAt)
        {
            string schoolCode = student.SchoolId.HasValue
                ? await _db.Schools.AsNoTracking().Where(sc => sc.Id == student.SchoolId.Value).Select(sc => sc.SchoolCode).FirstOrDefaultAsync()
                : null;
            string classSchoolYear = classId.HasValue
                ? await _db.Classes.AsNoTracking().Where(c => c.Id == classId.Value).Select(c => c.SchoolYear).FirstOrDefaultAsync()
                : null;
            string schoolYear = PracticeFolderPaths.SchoolYearOf(classSchoolYear, recordCreatedAt);
            return PracticeFolderPaths.ForPractice(student.SchoolId, schoolCode, schoolYear, topic.Id,
                topic.Title, classId, student.ClassName, student.Grade ?? topic.Grade);
        }

        public async Task<model_Result<StudentPractice>> StartOrResumePracticeAsync(int topicId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
            {
                return model_Result<StudentPractice>.Fail("Chỉ tài khoản Học sinh đã cập nhật Khối lớp mới có thể thực hiện bài thực hành.");
            }

            try
            {
                using (LoadMetrics.MeasureTransaction())
                using (var transaction = _db.Database.BeginTransaction(IsolationLevel.RepeatableRead))
                {
                    // The key deliberately excludes class: the existing lookup accepts null legacy
                    // class and must serialize with a class-specific request. SQL lock ownership is
                    // the transaction, not a process or thread; no app-pool-local semaphore.
                    if (!await AcquireStudentTopicLockAsync(_db, currentUser.UserId, topicId))
                        return model_Result<StudentPractice>.Fail("Bài thực hành đang được chuẩn bị. Hãy thử lại sau ít giây.");
                    var topic = await AccessScopeService.PracticeTopicsInSchool(_db.PracticeTopics.AsNoTracking(), currentUser.SchoolId)
                        .FirstOrDefaultAsync(t => t.Id == topicId && t.IsPublished);

                    if (topic == null)
                    {
                        return model_Result<StudentPractice>.Fail("Không tìm thấy chủ đề thực hành hoặc chủ đề đã bị khóa.");
                    }

                    if (!_accessScope.CanStudentAccessMaterial(currentUser, topic.SchoolId, topic.Grade, currentUser.Grade.Value))
                    {
                        return model_Result<StudentPractice>.Fail("Bài thực hành này không thuộc Khối hoặc Trường học của bạn.");
                    }

                    int? currentClassId = currentUser.ClassId;
                    var existingPractice = await _db.StudentPractices
                        .Where(p => p.TopicId == topic.Id && p.StudentId == currentUser.UserId
                            && (!currentClassId.HasValue || p.ClassId == currentClassId || !p.ClassId.HasValue))
                        .OrderByDescending(p => p.Id)
                        .Select(p => (int?)p.Id)
                        .FirstOrDefaultAsync();
                    StudentPractice practice = null;
                    if (existingPractice.HasValue)
                    {
                        await LockPracticeForUpdateAsync(_db, existingPractice.Value);
                        practice = await _db.StudentPractices.FindAsync(existingPractice.Value);
                        if (practice != null && await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                            return model_Result<StudentPractice>.Fail(PracticeClosurePolicy.PendingMessage);
                    }

                    int durationMins = topic.DefaultDurationMinutes > 0 ? topic.DefaultDurationMinutes : 45;

                    if ((practice?.AppType ?? topic.AppType) == WorkspaceAppType.DrawIO)
                    {
                        var result = await StartOrResumeDrawingAsync(topic, practice, currentUser, durationMins);
                        transaction.Commit();
                        return result;
                    }

                    if (practice != null && practice.IsPreparingFile)
                    {
                        var result = await ResumePreparingPracticeAsync(topic, practice, currentUser);
                        transaction.Commit();
                        PracticeDriveQueueWorker.Wake();
                        return result;
                    }

                    if (practice != null && !practice.UsesPrivateStorage)
                    {
                        return model_Result<StudentPractice>.Fail("Tệp cũ chưa được chuyển sang chế độ riêng tư. Em vẫn có thể xem lại bài làm.");
                    }

                    if (practice != null)
                    {
                        string lockReason = ReopenBlockReason(practice);
                        if (lockReason != null)
                        {
                            return model_Result<StudentPractice>.Fail(lockReason);
                        }

                        if (practice.EditExpiresAt <= DateTime.Now)
                        {
                            await PracticeDriveQueue.EnqueueExpiryLockAsync(_db, practice.Id);
                            await _db.SaveChangesAsync();
                            transaction.Commit();
                            PracticeDriveQueueWorker.Wake();
                            return model_Result<StudentPractice>.Fail("Bài thực hành đã hết thời gian chỉnh sửa.");
                        }

                        var reopen = await PracticeDriveQueue.FindForUpdateAsync(_db, PracticeDriveJobKind.ReopenPracticeFile, practice.Id);
                        if (PracticeDriveQueue.IsReopenCompleted(reopen) &&
                            PracticeDriveQueue.CanResumePractice(practice, DateTime.Now) &&
                            practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit)
                        {
                            _db.PracticeDriveJobs.Remove(reopen);
                            if (!practice.WorkspaceOpenId.HasValue) practice.WorkspaceOpenId = Guid.NewGuid();
                            await _db.SaveChangesAsync();
                            transaction.Commit();
                            _db.Entry(practice).State = EntityState.Detached;
                            practice.Topic = topic;
                            return model_Result<StudentPractice>.Success(practice, "Đã mở lại quyền chỉnh sửa bài thực hành.");
                        }

                        // A claimed expiry lock may still be executing Drive; do not grant while it is active.
                        var expiryLock = await PracticeDriveQueue.FindForUpdateAsync(_db, PracticeDriveJobKind.LockPracticeFile, practice.Id);
                        if (expiryLock?.LeaseToken.HasValue == true)
                            return model_Result<StudentPractice>.Fail("Bài thực hành đang được khóa. Hãy thử lại sau.");
                        await PracticeDriveQueue.CancelPendingAsync(_db, PracticeDriveJobKind.LockPracticeFile, practice.Id);
                        if (reopen == null || reopen.FailedAtUtc.HasValue || PracticeDriveQueue.IsReopenCompleted(reopen))
                        {
                            // Google and drawing use the same monotonic browser-open identity.
                            // Polling/retrying an already queued open keeps this generation.
                            practice.WorkspaceOpenId = Guid.NewGuid();
                            await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.ReopenPracticeFile, practice.Id,
                                studentEmail: await FindOptionalGoogleEmailAsync(_db, currentUser));
                            await _db.SaveChangesAsync();
                        }
                        transaction.Commit();
                        PracticeDriveQueueWorker.Wake();
                        _db.Entry(practice).State = EntityState.Detached;
                        practice.Topic = topic;
                        return model_Result<StudentPractice>.Success(practice, PracticeDriveQueue.PreparingMessage);
                    }

                    string safeClassName = !string.IsNullOrWhiteSpace(currentUser.ClassName) ? currentUser.ClassName : $"K{(int)topic.Grade}";
                    string cloudFileName = $"[{safeClassName}]_{currentUser.FullName}_{topic.Title}";

                    var newPractice = new StudentPractice
                    {
                        TopicId = topic.Id,
                        Topic = null,
                        StudentId = currentUser.UserId,
                        ClassId = currentUser.ClassId,
                        PracticeTitle = cloudFileName,
                        AppType = topic.AppType,
                        CloudFileId = string.Empty,
                        FileUrl = string.Empty,
                        EmbedUrl = string.Empty,
                        AccessMode = WorkspaceAccessMode.AnyoneCanEdit,
                        WorkspaceOpenId = Guid.NewGuid(),
                        StorageVersion = _storageVersion(),
                        EditExpiresAt = DateTime.Now.AddMinutes(durationMins),
                        Status = PracticeStatus.InProgress,
                        CreatedAt = DateTime.Now
                    };

                    _db.StudentPractices.Add(newPractice);
                    await _db.SaveChangesAsync();
                    await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.CreatePracticeFile, newPractice.Id,
                        topic.TemplateFileId, cloudFileName, await FindOptionalGoogleEmailAsync(_db, currentUser));
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                    PracticeDriveQueueWorker.Wake();

                    _db.Entry(newPractice).State = EntityState.Detached;
                    newPractice.Topic = topic;

                    return model_Result<StudentPractice>.Success(newPractice, PracticeDriveQueue.PreparingMessage);
                }
            }
            catch (Exception ex)
            {
                if (DriveBusyException.IsBusy(ex)) return model_Result<StudentPractice>.Fail(DriveBusyException.UserMessage);
                return model_Result<StudentPractice>.Fail(SafeErrors.PublicMessage(ex, "Practice.Start", "Chưa thể khởi tạo bài thực hành. Vui lòng thử lại."));
            }
        }

        /// <summary>
        /// Bài đang chờ hàng đợi tạo tệp: không gọi Drive, chỉ kích hoạt lại việc tạo tệp nếu lần trước thất bại.
        /// </summary>
        private async Task<model_Result<StudentPractice>> ResumePreparingPracticeAsync(PracticeTopic topic, StudentPractice practice,
            UserSessionModel currentUser)
        {
            string lockReason = ReopenBlockReason(practice);
            if (lockReason != null)
            {
                return model_Result<StudentPractice>.Fail(lockReason);
            }

            practice.AccessMode = WorkspaceAccessMode.AnyoneCanEdit;
            practice.Status = PracticeStatus.InProgress;
            var job = await PracticeDriveQueue.FindForUpdateAsync(_db, PracticeDriveJobKind.CreatePracticeFile, practice.Id);
            if (job == null || job.FailedAtUtc.HasValue)
            {
                practice.WorkspaceOpenId = Guid.NewGuid();
                await PracticeDriveQueue.EnqueueAsync(_db, PracticeDriveJobKind.CreatePracticeFile, practice.Id,
                    topic.TemplateFileId, practice.PracticeTitle, await FindOptionalGoogleEmailAsync(_db, currentUser));
            }

            if (!practice.WorkspaceOpenId.HasValue) practice.WorkspaceOpenId = Guid.NewGuid();
            practice.Topic = null;
            await _db.SaveChangesAsync();
            _db.Entry(practice).State = EntityState.Detached;
            practice.Topic = topic;
            return model_Result<StudentPractice>.Success(practice, PracticeDriveQueue.PreparingMessage);
        }


        /// <summary>
        /// Read only: a refresh/status poll must not create a practice, renew a
        /// drawing session, enqueue/cancel work or reopen Drive permission.
        /// </summary>
        public async Task<model_Result<StudentPractice>> GetOpenedWorkspaceAsync(int topicId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
                return model_Result<StudentPractice>.Fail("Không tìm thấy bài thực hành.");

            var topic = await AccessScopeService.PracticeTopicsInSchool(_db.PracticeTopics.AsNoTracking(), currentUser.SchoolId)
                .FirstOrDefaultAsync(t => t.Id == topicId && t.IsPublished);
            if (topic == null || !_accessScope.CanStudentAccessMaterial(currentUser, topic.SchoolId, topic.Grade, currentUser.Grade.Value))
                return model_Result<StudentPractice>.Fail("Không tìm thấy bài thực hành hoặc bài đã bị khóa.");

            int? classId = currentUser.ClassId;
            var practice = await _db.StudentPractices.AsNoTracking()
                .Where(p => p.TopicId == topic.Id && p.StudentId == currentUser.UserId &&
                    (!classId.HasValue || p.ClassId == classId || !p.ClassId.HasValue))
                .OrderByDescending(p => p.Id).FirstOrDefaultAsync();
            if (practice == null)
                return model_Result<StudentPractice>.Fail("Vui lòng bấm Bắt đầu thực hành trong danh sách.");
            if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                return model_Result<StudentPractice>.Fail(PracticeClosurePolicy.PendingMessage);
            string blocked = ReopenBlockReason(practice);
            if (blocked != null) return model_Result<StudentPractice>.Fail(blocked);
            practice.Topic = topic;

            if (practice.AppType != WorkspaceAppType.DrawIO)
            {
                var reopen = await _db.PracticeDriveJobs.AsNoTracking().SingleOrDefaultAsync(j =>
                    j.Kind == PracticeDriveJobKind.ReopenPracticeFile && j.TargetId == practice.Id);
                if (practice.IsPreparingFile || PracticeDriveQueue.IsReopenPending(reopen) || reopen?.FailedAtUtc.HasValue == true)
                    return model_Result<StudentPractice>.Success(practice, PracticeDriveQueue.PreparingMessage);
                if (!practice.UsesPrivateStorage)
                    return model_Result<StudentPractice>.Fail("Tệp cũ chưa được chuyển sang chế độ riêng tư. Em vẫn có thể xem lại bài làm.");
            }

            if (practice.Status != PracticeStatus.InProgress ||
                practice.AccessMode != WorkspaceAccessMode.AnyoneCanEdit ||
                (practice.EditExpiresAt.HasValue && practice.EditExpiresAt.Value <= DateTime.Now))
                return model_Result<StudentPractice>.Fail("Bài thực hành chưa được mở hoặc đã hết thời gian. Vui lòng xác nhận mở lại từ danh sách.");

            if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                return model_Result<StudentPractice>.Fail(PracticeClosurePolicy.PendingMessage);
            return model_Result<StudentPractice>.Success(practice);
        }

        public async Task<model_Result<bool>> GetPracticeFileStatusAsync(int practiceId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent)
            {
                return model_Result<bool>.Fail("Không tìm thấy bài thực hành.");
            }

            var practice = await AccessScopeService.PracticesOwnedByStudent(_db.StudentPractices.AsNoTracking(), currentUser.UserId)
                .Where(p => p.Id == practiceId).Select(p => new { p.AppType, p.CloudFileId }).FirstOrDefaultAsync();
            if (practice == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy bài thực hành.");
            }

            if (await PracticeClosureIntent.HasActiveAsync(_db, practiceId))
                return model_Result<bool>.Fail(PracticeClosurePolicy.PendingMessage);
            var reopen = await _db.PracticeDriveJobs.AsNoTracking().SingleOrDefaultAsync(j =>
                j.Kind == PracticeDriveJobKind.ReopenPracticeFile && j.TargetId == practiceId);
            if (reopen?.FailedAtUtc.HasValue == true)
                return model_Result<bool>.Fail(PracticeDriveQueue.FailedMessage);
            if (PracticeDriveQueue.IsReopenPending(reopen))
                return model_Result<bool>.Success(false, PracticeDriveQueue.PreparingMessage);
            if (practice.AppType == WorkspaceAppType.DrawIO || !string.IsNullOrEmpty(practice.CloudFileId))
                return model_Result<bool>.Success(true);

            bool failed = await _db.PracticeDriveJobs.AsNoTracking().AnyAsync(j => j.Kind == PracticeDriveJobKind.CreatePracticeFile &&
                j.TargetId == practiceId && j.FailedAtUtc != null);
            return failed
                ? model_Result<bool>.Fail(PracticeDriveQueue.FailedMessage)
                : model_Result<bool>.Success(false, PracticeDriveQueue.PreparingMessage);
        }

        private async Task<model_Result<StudentPractice>> StartOrResumeDrawingAsync(PracticeTopic topic,
            StudentPractice existingPractice, UserSessionModel currentUser, int durationMins)
        {
            if (existingPractice != null)
            {
                string lockReason = ReopenBlockReason(existingPractice);
                if (lockReason != null)
                {
                    return model_Result<StudentPractice>.Fail(lockReason);
                }

                OpenDrawing(existingPractice, durationMins);
                existingPractice.Topic = null;
                await _db.SaveChangesAsync();

                _db.Entry(existingPractice).State = EntityState.Detached;
                existingPractice.Topic = topic;
                return model_Result<StudentPractice>.Success(existingPractice, "Đã mở lại bài vẽ sơ đồ.");
            }

            string safeClassName = !string.IsNullOrWhiteSpace(currentUser.ClassName) ? currentUser.ClassName : $"K{(int)topic.Grade}";
            var newPractice = NewDrawingPractice(topic, currentUser, $"[{safeClassName}]_{currentUser.FullName}_{topic.Title}", durationMins,
                _storageVersion());
            _db.StudentPractices.Add(newPractice);
            await _db.SaveChangesAsync();

            _db.Entry(newPractice).State = EntityState.Detached;
            newPractice.Topic = topic;
            return model_Result<StudentPractice>.Success(newPractice, "Khởi tạo bài vẽ sơ đồ thành công.");
        }

        /// <summary>
        /// Bài draw.io không có tệp Google Drive: sơ đồ được nộp dưới dạng ảnh PNG lưu trong StudentPracticeImages.
        /// </summary>
        internal static StudentPractice NewDrawingPractice(PracticeTopic topic, UserSessionModel student, string title, int durationMins,
            int storageVersion = PracticeStorageVersions.V1)
        {
            var practice = new StudentPractice
            {
                TopicId = topic.Id,
                StudentId = student.UserId,
                ClassId = student.ClassId,
                PracticeTitle = title,
                AppType = WorkspaceAppType.DrawIO,
                CloudFileId = string.Empty,
                FileUrl = ExamPracticeRules.DrawIoEmbedUrl,
                EmbedUrl = ExamPracticeRules.DrawIoEmbedUrl,
                StorageVersion = storageVersion,
                CreatedAt = DateTime.Now
            };
            OpenDrawing(practice, durationMins);
            return practice;
        }

        /// <summary>
        /// Mỗi lần mở bài draw.io nhận một WorkspaceOpenId mới, kể cả hai lần mở trong cùng một nhịp đồng hồ.
        /// </summary>
        internal static void OpenDrawing(StudentPractice practice, int durationMins)
        {
            practice.AccessMode = WorkspaceAccessMode.AnyoneCanEdit;
            practice.EditExpiresAt = DateTime.Now.AddMinutes(durationMins);
            practice.Status = PracticeStatus.InProgress;
            practice.WorkspaceOpenId = Guid.NewGuid();
        }

        /// <summary>
        /// Quyết định lệnh đóng bài draw.io:
        /// - bài đã khóa: lệnh đóng bỏ qua (giữ thời điểm thu/nộp đã lưu); riêng Nộp bài cho bài chỉ tạm khóa bị từ chối rõ ràng
        ///   để học sinh mở lại và xác nhận đúng ảnh mới nhất;
        /// - lệnh đóng tự động (pagehide) mang mã của một lần mở cũ thì bỏ qua để không khóa lần mở mới.
        /// Nộp bài, đóng chủ động và khóa của giáo viên không gửi mã; lệnh đóng không bao giờ mở khóa.
        /// </summary>
        internal static DrawingCloseAction ResolveDrawingClose(StudentPractice practice, UserSessionModel user, bool markAsSubmitted, Guid? openedToken)
        {
            if (practice.AppType != WorkspaceAppType.DrawIO)
            {
                return DrawingCloseAction.Apply;
            }

            if (practice.AccessMode == WorkspaceAccessMode.AnyoneViewOnly)
            {
                return markAsSubmitted && practice.Status == PracticeStatus.InProgress
                    ? DrawingCloseAction.Refuse
                    : DrawingCloseAction.Ignore;
            }

            bool staleAutoClose = !markAsSubmitted && openedToken.HasValue && user != null && user.IsStudent &&
                practice.WorkspaceOpenId != openedToken;
            return staleAutoClose ? DrawingCloseAction.Ignore : DrawingCloseAction.Apply;
        }

        internal static string ReopenBlockReason(StudentPractice practice)
        {
            if (practice.Status == PracticeStatus.Graded)
            {
                return "Bài thực hành này đã được Giáo viên chấm điểm và khóa chỉnh sửa. Vui lòng xem lại bài ở chế độ Chỉ xem.";
            }

            if ((practice.Status == PracticeStatus.Submitted || practice.Status == PracticeStatus.Reviewed) &&
                practice.AccessMode == WorkspaceAccessMode.AnyoneViewOnly)
            {
                return "Bài thực hành đã nộp và khóa quyền chỉnh sửa. Bạn chỉ có thể xem lại bài làm.";
            }

            return null;
        }

        /// <summary>
        /// Học sinh chỉ nộp ảnh cho bài draw.io của chính mình khi bài còn đang mở (chưa nộp/khóa, chưa chấm).
        /// </summary>
        internal static string DrawingUploadBlockReason(StudentPractice practice, UserSessionModel student)
        {
            if (practice == null || student == null || !student.IsStudent || practice.StudentId != student.UserId)
            {
                return "Không tìm thấy bài thực hành.";
            }

            if (practice.AppType != WorkspaceAppType.DrawIO)
            {
                return "Bài này làm trực tiếp trên tệp Google, không cần nộp ảnh.";
            }

            if (practice.ClassId.HasValue && student.ClassId.HasValue && practice.ClassId != student.ClassId)
            {
                return "Bài thực hành này thuộc lớp cũ. Em chỉ có thể xem lại bài làm.";
            }

            if (practice.Status != PracticeStatus.InProgress || practice.AccessMode != WorkspaceAccessMode.AnyoneCanEdit)
            {
                return "Bài thực hành đã nộp hoặc đã khóa. Hãy mở lại bài trước khi nộp ảnh mới.";
            }

            return null;
        }

        public async Task<model_Result<bool>> UploadDrawingAsync(int practiceId, byte[] content, UserSessionModel currentUser, Guid? requestId = null)
        {
            if (!ExamPracticeRules.IsPng(content))
            {
                return model_Result<bool>.Fail("Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB).");
            }

            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
            {
                return model_Result<bool>.Fail("Chỉ học sinh mới nộp được ảnh sơ đồ.");
            }

            var uploadId = requestId ?? Guid.NewGuid();
            if (uploadId == Guid.Empty) return model_Result<bool>.Fail("Mã lưu ảnh không hợp lệ.");
            string digest = PracticeDrawingUploadOutbox.Digest(content);
            PracticeDrawingUploadOutbox.Receipt existing;
            try
            {
                existing = requestId.HasValue
                    ? await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId, PracticeDrawingUploadOutbox.PracticeKind,
                        practiceId, 0, currentUser.UserId, digest) : null;
            }
            catch (InvalidOperationException)
            {
                return model_Result<bool>.Fail("Mã lưu ảnh không hợp lệ.");
            }
            if (existing != null)
                return await ProcessDrawingReceiptAsync(uploadId, practiceId, currentUser.UserId, digest);

            // SQL V1 retains its atomic direct write. V2 commits a durable intent, then performs
            // remote staging outside the transaction and atomically swaps the image on recheck.
            bool queued = false;
            using (var transaction = _db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable))
            {
                await LockPracticeForUpdateAsync(_db, practiceId);
                if (await PracticeClosureIntent.HasActiveAsync(_db, practiceId))
                    return model_Result<bool>.Fail(PracticeClosurePolicy.PendingMessage);
                var practice = await AccessScopeService.PracticesOwnedByStudent(_db.StudentPractices, currentUser.UserId)
                    .FirstOrDefaultAsync(p => p.Id == practiceId);
                string blocked = DrawingUploadBlockReason(practice, currentUser);
                if (blocked != null)
                {
                    return model_Result<bool>.Fail(blocked);
                }

                var topic = practice.TopicId.HasValue
                    ? await AccessScopeService.PracticeTopicsInSchool(_db.PracticeTopics.AsNoTracking(), currentUser.SchoolId)
                        .FirstOrDefaultAsync(t => t.Id == practice.TopicId.Value && t.IsPublished)
                    : null;
                if (topic == null || !_accessScope.CanStudentAccessMaterial(currentUser, topic.SchoolId, topic.Grade, currentUser.Grade.Value))
                {
                    return model_Result<bool>.Fail("Bài thực hành này không thuộc Khối hoặc Trường học của bạn.");
                }

                if (practice.StorageVersion == PracticeStorageVersions.V2)
                {
                    if (!(_cloudProvider is IPracticeDrawingStagingStorage) || !topic.SchoolId.HasValue ||
                        practice.EditExpiresAt <= DateTime.Now)
                        return model_Result<bool>.Fail("Không thể lưu ảnh cho phiên thực hành đã kết thúc.");
                    var path = await PracticeFolderPathAsync(topic, practice.ClassId, currentUser, practice.CreatedAt);
                    queued = await PracticeDrawingUploadOutbox.EnqueueAsync(_db, new PracticeDrawingUploadOutbox.Intent
                    {
                        RequestId = uploadId, TargetKind = PracticeDrawingUploadOutbox.PracticeKind, TargetId = practice.Id,
                        StudentId = currentUser.UserId, SchoolId = topic.SchoolId.Value, ClassId = currentUser.ClassId,
                        ExpectedOpenId = practice.WorkspaceOpenId, ExpectedFileId = practice.DrawingFileId,
                        ExpectedExpiresAt = practice.EditExpiresAt, Payload = content, PayloadSha256 = digest,
                        FolderPathJson = Newtonsoft.Json.JsonConvert.SerializeObject(path),
                        FileName = PracticeFolderPaths.Clean(practice.PracticeTitle, "Drawing") + ".png"
                    });
                    if (!queued) return model_Result<bool>.Fail(PracticeDrawingUploadOutbox.BusyMessage);
                    transaction.Commit();
                }
                else
                {
                DateTime now = DateTime.Now;
                var image = await _db.StudentPracticeImages.FirstOrDefaultAsync(i => i.PracticeId == practice.Id);
                if (image == null)
                {
                    image = new StudentPracticeImage { PracticeId = practice.Id };
                    _db.StudentPracticeImages.Add(image);
                }

                image.Content = content;
                image.ContentType = "image/png";
                image.UploadedAt = now;
                await _db.SaveChangesAsync();
                transaction.Commit();
                return model_Result<bool>.Success(true, "Đã lưu ảnh sơ đồ.");
                }
            }
            return await ProcessDrawingReceiptAsync(uploadId, practiceId, currentUser.UserId, digest);
        }

        private async Task<model_Result<bool>> ProcessDrawingReceiptAsync(Guid uploadId, int practiceId, int studentId, string digest)
        {
            var receipt = await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId,
                PracticeDrawingUploadOutbox.PracticeKind, practiceId, 0, studentId, digest);
            if (receipt != null && !receipt.Applied && !receipt.Rejected)
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    try { await PracticeDrawingUploadOutbox.ProcessNextAsync(PracticeDrawingUploadOutbox.OpenLike(_db), _cloudProvider,
                        _cloudProvider as IPracticeDrawingStagingStorage, _folders, uploadId, timeout.Token); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        await PracticeDrawingUploadOutbox.RecordClaimFailureAsync(_db, uploadId, studentId, ex);
                        System.Diagnostics.Trace.TraceWarning("Drawing request deferred: {0}", PracticeDrawingUploadOutbox.SafeFailureCategory("claim", ex));
                    }
                }
                PracticeDrawingUploadWorker.Wake();
                receipt = await PracticeDrawingUploadOutbox.ReadReceiptAsync(_db, uploadId,
                    PracticeDrawingUploadOutbox.PracticeKind, practiceId, 0, studentId, digest);
            }
            return receipt?.Applied == true ? model_Result<bool>.Success(true, "Đã lưu ảnh sơ đồ.") :
                model_Result<bool>.Fail(receipt?.Rejected == true ? PracticeDrawingUploadOutbox.RejectedMessage : PracticeDrawingUploadOutbox.PendingMessage);
        }

        public async Task<model_Result<StudentPracticeImage>> GetDrawingAsync(int practiceId, UserSessionModel currentUser)
        {
            var review = await GetPracticeForReviewAsync(practiceId, currentUser);
            if (!review.IsSuccess || review.Data.AppType != WorkspaceAppType.DrawIO)
            {
                return model_Result<StudentPracticeImage>.Fail("Không tìm thấy ảnh sơ đồ.");
            }

            if (!string.IsNullOrWhiteSpace(review.Data.DrawingFileId))
            {
                try
                {
                    var bytes = await _cloudProvider.DownloadPrivateImageAsync(review.Data.DrawingFileId);
                    return model_Result<StudentPracticeImage>.Success(new StudentPracticeImage
                    {
                        PracticeId = practiceId,
                        Content = bytes,
                        ContentType = "image/png"
                    });
                }
                catch (Exception)
                {
                    return model_Result<StudentPracticeImage>.Fail("Không tải được ảnh sơ đồ từ Google Drive.");
                }
            }

            var image = await _db.StudentPracticeImages.AsNoTracking().FirstOrDefaultAsync(i => i.PracticeId == practiceId);
            return image == null
                ? model_Result<StudentPracticeImage>.Fail("Học sinh chưa nộp ảnh sơ đồ.")
                : model_Result<StudentPracticeImage>.Success(image);
        }

        public async Task<bool> HasDrawingAsync(int practiceId)
        {
            return await _db.StudentPractices.AnyAsync(p => p.Id == practiceId && p.DrawingFileId != null) ||
                await _db.StudentPracticeImages.AnyAsync(i => i.PracticeId == practiceId);
        }

        private Task<bool> CanAccessPracticeRecordAsync(UserSessionModel currentUser, StudentPractice practice, bool includeArchivedClasses)
        {
            if (currentUser == null || practice == null)
            {
                return Task.FromResult(false);
            }

            if (currentUser.IsStudent)
            {
                return Task.FromResult(practice.StudentId == currentUser.UserId);
            }

            return practice.Topic == null
                ? Task.FromResult(false)
                : AccessScopeService.CanAccessPracticeClassAsync(
                    _accessScope, currentUser, practice, includeArchivedClasses, practice.Topic.SubjectId);
        }

        private IQueryable<StudentPractice> GetAccessiblePracticeQuery(UserSessionModel currentUser)
        {
            return currentUser.IsStudent
                ? AccessScopeService.PracticesOwnedByStudent(_db.StudentPractices, currentUser.UserId)
                : AccessScopeService.StudentPracticesForStaff(_db.StudentPractices.Include(p => p.Topic), currentUser,
                    _accessScope.GetTeachingSubjectIds(currentUser));
        }

        internal static bool IsCurrentPracticeGoogleEmail(UserSessionModel user, string storedEmail)
        {
            return user.AuthProvider == AuthProviderType.Google &&
                   !string.IsNullOrWhiteSpace(user.VerifiedGoogleSubject) &&
                   !string.IsNullOrWhiteSpace(storedEmail) &&
                   string.Equals(storedEmail, user.VerifiedGoogleEmail, StringComparison.OrdinalIgnoreCase);
        }

        internal static IQueryable<UserLogin> GoogleLinkForCurrentSession(IQueryable<UserLogin> links, UserSessionModel user)
        {
            if (user == null || (user.AuthProvider != AuthProviderType.Google && user.AuthProvider != AuthProviderType.Local))
            {
                return links.Where(l => false);
            }

            var userLinks = AccountOrchestratorService.GoogleLinksForUser(links, user.UserId);
            if (user.AuthProvider == AuthProviderType.Local)
            {
                return userLinks;
            }

            return string.IsNullOrWhiteSpace(user.VerifiedGoogleSubject)
                ? links.Where(l => false)
                : userLinks.Where(l => l.ProviderKey == user.VerifiedGoogleSubject);
        }

        internal static string SelectPracticeGoogleEmail(UserSessionModel user, IList<UserLogin> links)
        {
            if (user == null || links == null || links.Count != 1)
            {
                return null;
            }

            var link = links[0];
            if (link.UserId != user.UserId || link.Provider != AuthProviderType.Google ||
                string.IsNullOrWhiteSpace(link.ProviderKey) || string.IsNullOrWhiteSpace(link.ProviderEmail))
            {
                return null;
            }

            if (user.AuthProvider == AuthProviderType.Google &&
                (!string.Equals(link.ProviderKey, user.VerifiedGoogleSubject, StringComparison.Ordinal) ||
                 !IsCurrentPracticeGoogleEmail(user, link.ProviderEmail)))
            {
                return null;
            }

            return user.AuthProvider == AuthProviderType.Local || user.AuthProvider == AuthProviderType.Google
                ? link.ProviderEmail.Trim()
                : null;
        }

        internal static async Task<string> FindOptionalGoogleEmailAsync(ItExamDbContext db, UserSessionModel user)
        {
            var links = await GoogleLinkForCurrentSession(db.UserLogins.AsNoTracking(), user).Take(2).ToListAsync();
            return SelectPracticeGoogleEmail(user, links);
        }

        private IQueryable<PracticeTopic> GetAccessibleTopicQuery(UserSessionModel currentUser)
        {
            return AccessScopeService.PracticeTopicsForStaff(_db.PracticeTopics, currentUser,
                _accessScope.GetTeachingSubjectIds(currentUser));
        }

        public async Task<model_Result<bool>> CloseAndDowngradePracticeAsync(int practiceId, UserSessionModel currentUser,
            bool markAsSubmitted = true, Guid? openedToken = null, Guid? requestId = null)
        {
            if (currentUser == null)
                return model_Result<bool>.SessionFail(SessionVerifyStatus.SessionExpired, "Phiên đăng nhập đã hết hạn.");
            if (requestId == Guid.Empty)
                return model_Result<bool>.Fail("Mã đóng bài không hợp lệ.");

            Guid? accepted = null;
            bool outcomeMayBePending = false;
            try
            {
                QaIsolation.ThrowIfEnabled();
                using (var transaction = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    await LockPracticeForUpdateAsync(_db, practiceId);
                    var practice = await PracticeClosureIntent.IncludeScope(GetAccessiblePracticeQuery(currentUser))
                        .FirstOrDefaultAsync(p => p.Id == practiceId);
                    if (practice == null ||
                        !await CanAccessPracticeRecordAsync(currentUser, practice, includeArchivedClasses: false) ||
                        !await PracticeClosureIntent.ActorAuthorizedAsync(_db, practice, currentUser.UserId,
                            (int)currentUser.Role, currentUser.SchoolId, currentUser.ClassId))
                        return model_Result<bool>.Fail(PracticeClosurePolicy.ScopeMessage);

                    Guid? generation = currentUser.IsStudent ? openedToken : practice.WorkspaceOpenId;
                    var receipt = await PracticeClosureIntent.FindExistingAsync(_db, practice, currentUser, requestId,
                        markAsSubmitted, generation);
                    if (receipt != null)
                    {
                        if (receipt.CompletedAtUtc.HasValue)
                            return PracticeClosureIntent.Result(receipt);
                        outcomeMayBePending = true;
                        if (receipt.Matches(practice))
                            await PracticeClosureIntent.RearmHeldAsync(_db, receipt);
                        accepted = receipt.RequestId;
                        transaction.Commit();
                    }
                    else
                    {
                        bool active = await PracticeClosureIntent.HasActiveAsync(_db, practice.Id);
                        bool conflicting = await PracticeClosureIntent.HasConflictingDriveWorkAsync(_db, practice);
                        bool isDrawing = practice.AppType == WorkspaceAppType.DrawIO;
                        bool pendingDrawing = isDrawing && await PracticeClosureIntent.HasPendingDrawingAsync(_db, practice.Id);
                        bool hasDrawing = !isDrawing || !markAsSubmitted ||
                            practice.Status != PracticeStatus.InProgress || await HasDrawingAsync(practice.Id);
                        var plan = PracticeClosurePolicy.Evaluate(practice, currentUser, markAsSubmitted, openedToken,
                            hasDrawing, pendingDrawing, conflicting, active, actorAuthorized: true);
                        if (plan.Decision == PracticeClosureDecision.Reject)
                            return model_Result<bool>.Fail(plan.Message);
                        if (plan.Decision == PracticeClosureDecision.Ignore)
                            return model_Result<bool>.Success(false, plan.Message);

                        if (plan.Decision == PracticeClosureDecision.SqlOnly)
                        {
                            // No external Drive work exists for this path. The caller proved
                            // no concurrent/unknown writer for preparing, or a SQL-only drawing.
                            await PracticeDriveQueue.CancelPendingAsync(_db, PracticeDriveJobKind.ReopenPracticeFile, practice.Id);
                            PracticeClosurePolicy.Apply(practice, plan.Operation, DateTime.UtcNow.ToLocalTime());
                            await _db.SaveChangesAsync();
                            transaction.Commit();
                            return model_Result<bool>.Success(true, "Đã đóng bài thực hành.");
                        }

                        Guid nonce = requestId ?? Guid.NewGuid();
                        outcomeMayBePending = true; // lost SQL commit reply is ambiguous, keep nonce
                        if (!await PracticeClosureIntent.EnqueueAsync(_db, practice, currentUser, nonce, markAsSubmitted, plan.Operation))
                            return model_Result<bool>.Fail(PracticeClosurePolicy.ConflictingWorkMessage);
                        transaction.Commit(); // monotonic closure fence DURABLY accepted before any Drive
                        accepted = nonce;
                    }
                }

                PracticeDriveQueueWorker.Wake();
                // Fast path with the same exact fresh DB factory as the drawing outbox.
                // A background claimant or a slow Drive call may leave a durable pending
                // response; neither is an acknowledgment of a successful close.
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    try
                    {
                        await PracticeClosureIntent.ProcessNextAsync(PracticeDrawingUploadOutbox.OpenLike(_db),
                            _cloudProvider, accepted, timeout.Token);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { SafeErrors.Report(ex, "Practice.ClosureDeferred"); }
                }
                var final = await PracticeClosureIntent.ReadAsync(_db, accepted.Value);
                return PracticeClosureIntent.Result(final);
            }
            catch (Exception ex)
            {
                SafeErrors.Report(ex, "Practice.Close");
                return outcomeMayBePending
                    ? model_Result<bool>.Fail(PracticeClosurePolicy.PendingMessage, true)
                    : model_Result<bool>.Fail("Chưa thể khóa bài thực hành. Hãy thử lại.");
            }
        }

        internal static async Task<bool> AcquireStudentTopicLockAsync(ItExamDbContext db, int studentId, int topicId)
        {
            if (db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("Practice business lock requires a SQL transaction.");
            string resource = "ITExam.Practice.StudentTopic." + studentId.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "." + topicId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int result = await db.Database.SqlQuery<int>(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource=@p0, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=5000;
SELECT @result;", resource).SingleAsync();
            return result >= 0;
        }

        internal static Task LockPracticeForUpdateAsync(ItExamDbContext db, int id) =>
            db.Database.SqlQuery<int>("SELECT Id FROM dbo.StudentPractices WITH (UPDLOCK) WHERE Id = @p0", id).ToListAsync();

        internal static Task PublishSubmittedFileAsync(IPracticeFileStorage storage, StudentPractice practice,
            bool allowPrivateDrawing = true)
        {
            var fileId = practice.AppType == WorkspaceAppType.DrawIO ? practice.DrawingFileId : practice.CloudFileId;
            return string.IsNullOrWhiteSpace(fileId)
                ? Task.CompletedTask
                : storage.SetSubmittedPracticeViewerAsync(fileId, practice.PermissionId, practice.AppType, allowPrivateDrawing);
        }

        internal static void MarkPracticeClosed(StudentPractice practice, DateTime closedAt, bool submitted)
        {
            practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            practice.EditExpiresAt = null;
            practice.ClosedOrSubmittedAt = closedAt;
            if (submitted && practice.Status == PracticeStatus.InProgress)
                practice.Status = PracticeStatus.Submitted;
        }

        public async Task<model_Result<StudentPractice>> GetPracticeForReviewAsync(int practiceId, UserSessionModel currentUser)
        {
            if (currentUser == null)
            {
                return model_Result<StudentPractice>.SessionFail(SessionVerifyStatus.SessionExpired, "Vui lòng đăng nhập.");
            }

            var practice = await GetAccessiblePracticeQuery(currentUser)
                .Include(p => p.Student)
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == practiceId);

            if (practice == null)
            {
                return model_Result<StudentPractice>.Fail("Không tìm thấy bài thực hành.");
            }

            if (!await CanAccessPracticeRecordAsync(currentUser, practice, includeArchivedClasses: true))
            {
                return model_Result<StudentPractice>.Fail("Bạn không có quyền xem bài thực hành này.");
            }

            if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                return model_Result<StudentPractice>.Fail(PracticeClosurePolicy.PendingMessage);
            return model_Result<StudentPractice>.Success(practice);
        }

        public async Task<model_Result<Stream>> ExportPracticePdfAsync(int practiceId, UserSessionModel currentUser)
        {
            var result = await GetPracticeForReviewAsync(practiceId, currentUser);
            if (!result.IsSuccess) return model_Result<Stream>.Fail(result.Message);

            var practice = result.Data;
            if (practice.AppType == WorkspaceAppType.DrawIO || string.IsNullOrWhiteSpace(practice.CloudFileId))
            {
                return model_Result<Stream>.Fail("Bài draw.io không có tệp Google để xuất PDF.");
            }

            return model_Result<Stream>.Success(await _cloudProvider.ExportPracticePdfAsync(practice.CloudFileId,
                practice.UsesPrivateStorage));
        }

        internal static CloudNativeDocType MapWorkspaceAppToDocType(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleDocs:
                    return CloudNativeDocType.Document;
                case WorkspaceAppType.GoogleSheets:
                    return CloudNativeDocType.Spreadsheet;
                case WorkspaceAppType.GoogleSlides:
                    return CloudNativeDocType.Presentation;
                default:
                    throw new InvalidOperationException("Ứng dụng thực hành này không tạo tệp Google Drive.");
            }
        }

        public async Task<model_Result<object>> GradePracticeAsync(int? practiceId, string scoreRaw, string teacherFeedback, UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<object>.Fail("Chỉ Giáo viên hoặc Quản trị viên mới có quyền chấm điểm bài thực hành.");
            }

            if (!practiceId.HasValue || practiceId.Value < 0)
            {
                return model_Result<object>.Fail("Mã bài thực hành không hợp lệ.");
            }

            decimal? parsedScore = null;
            if (!string.IsNullOrWhiteSpace(scoreRaw))
            {
                string normalized = scoreRaw.Trim().Replace(',', '.');
                if (!decimal.TryParse(
                        normalized,
                        System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out decimal val))
                {
                    return model_Result<object>.Fail("Giá trị điểm số không hợp lệ. Vui lòng nhập số từ 0 đến 10.");
                }

                if (val < 0m || val > 10m)
                {
                    return model_Result<object>.Fail("Điểm số phải nằm trong khoảng từ 0 đến 10.");
                }

                parsedScore = Math.Round(val, 2, MidpointRounding.AwayFromZero);
            }

            string cleanFeedback = string.IsNullOrWhiteSpace(teacherFeedback)
                ? null
                : teacherFeedback.Trim();

            if (cleanFeedback != null && cleanFeedback.Length > 1000)
            {
                return model_Result<object>.Fail("Lời nhận xét không được vượt quá 1000 ký tự.");
            }

            using (var transaction = _db.Database.BeginTransaction())
            {
                // Once Grade schema activates, flag-off pauses new admissions;
                // an old page/API must never bypass revision/fence through legacy writes.
                if(await PracticeGradeActivation.ModeAsync(_db)!=GradeAdmissionMode.Legacy)
                    return model_Result<object>.Fail(PracticeGradeTransport.Unavailable);
                await LockPracticeForUpdateAsync(_db, practiceId.Value);
                var practice = await GetAccessiblePracticeQuery(currentUser).FirstOrDefaultAsync(p => p.Id == practiceId.Value);
                if (practice == null)
                {
                    return model_Result<object>.Fail("Không tìm thấy bài thực hành của học sinh.");
                }

                if (!await CanAccessPracticeRecordAsync(currentUser, practice, includeArchivedClasses: false))
                {
                    return model_Result<object>.Fail("Bạn không có quyền chấm điểm bài thực hành của học sinh lớp khác.");
                }

                if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                    return model_Result<object>.Fail(PracticeClosurePolicy.PendingMessage);
                if (practice.AppType != WorkspaceAppType.DrawIO &&
                    await PracticeDriveQueue.HasPendingReopenAsync(_db, practice.Id))
                    return model_Result<object>.Fail("Tệp đang được mở quyền chỉnh sửa. Hãy thử chấm lại sau ít giây.");

                await PracticeDriveQueue.CancelPendingAsync(_db, PracticeDriveJobKind.ReopenPracticeFile, practice.Id);
                if (!await ApplyGradeAsync(_cloudProvider, practice, currentUser.UserId, parsedScore, cleanFeedback))
                {
                    return model_Result<object>.Fail("Tệp cũ còn mở quyền sửa. Hãy liên hệ quản trị viên để chuyển tệp sang chế độ riêng tư.");
                }

                await _db.SaveChangesAsync();
                transaction.Commit();

                return model_Result<object>.Success(new
                {
                    PracticeId = practice.Id,
                    Score = practice.Score,
                    TeacherFeedback = practice.TeacherFeedback,
                    GradedAtText = practice.GradedAt.Value.ToString("dd/MM/yyyy HH:mm")
                }, "Đã lưu điểm và lời nhận xét bài thực hành.");
            }
        }

        internal static async Task<bool> ApplyGradeAsync(IPracticeFileStorage cloudProvider, StudentPractice practice,
            int teacherId, decimal? score, string feedback)
        {
            bool publish = practice.AppType == WorkspaceAppType.DrawIO || practice.UsesPrivateStorage;
            if (publish && (practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit || practice.Status == PracticeStatus.InProgress))
                await PublishSubmittedFileAsync(cloudProvider, practice);

            if (practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && !string.IsNullOrWhiteSpace(practice.CloudFileId))
            {
                if (!practice.UsesPrivateStorage) return false;

                practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                practice.EditExpiresAt = null;
                if (!practice.ClosedOrSubmittedAt.HasValue)
                {
                    practice.ClosedOrSubmittedAt = DateTime.Now;
                }
            }

            if ((practice.AppType == WorkspaceAppType.DrawIO || practice.IsPreparingFile) &&
                practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit)
            {
                practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                practice.EditExpiresAt = null;
                if (!practice.ClosedOrSubmittedAt.HasValue)
                {
                    practice.ClosedOrSubmittedAt = DateTime.Now;
                }
            }

            practice.Score = score;
            practice.TeacherFeedback = feedback;
            practice.GradedAt = DateTime.Now;
            practice.GradedByUserId = teacherId;
            practice.Status = PracticeStatus.Graded;
            return true;
        }

        public async Task<model_Result<List<PracticeTopicListItemViewModel>>> GetPracticeTopicsForManageAsync(
            PracticeTopicFilterInputModel filter,
            UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsAdmin && !currentUser.IsTeacher))
            {
                return model_Result<List<PracticeTopicListItemViewModel>>.Fail("Bạn không có quyền quản lý bài thực hành.");
            }

            var query = GetAccessibleTopicQuery(currentUser).AsNoTracking();
            var assignments = AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(), currentUser,
                _accessScope.GetEffectiveTeacherSubjectId(currentUser), includeArchivedClasses: true);
            var submissions = GetAccessiblePracticeQuery(currentUser).Where(p =>
                assignments.Any(a => a.ClassId == (p.ClassId ?? p.Student.ClassId) && a.SubjectId == p.Topic.SubjectId));

            if (filter != null)
            {
                if (filter.Grade.HasValue)
                {
                    GradeLevel targetGrade = filter.Grade.Value;
                    query = query.Where(t => t.Grade == targetGrade);
                }

                if (filter.AppType.HasValue)
                {
                    WorkspaceAppType targetApp = filter.AppType.Value;
                    query = query.Where(t => t.AppType == targetApp);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(t => t.Title.Contains(kw));
                }
            }

            var rawList = await query
                .OrderBy(t => t.Grade)
                .ThenByDescending(t => t.CreatedAt)
                .Select(t => new
                {
                    t.Id,
                    t.Grade,
                    t.AppType,
                    t.Title,
                    t.DefaultDurationMinutes,
                    SubmissionCount = submissions.Count(p => p.TopicId == t.Id),
                    t.CreatedAt
                })
                .ToListAsync();

            var items = rawList.Select(t => new PracticeTopicListItemViewModel
            {
                Id = t.Id,
                Grade = t.Grade,
                AppType = t.AppType,
                AppTypeName = PracticeAppDisplay.Name(t.AppType),
                Title = t.Title,
                DefaultDurationMinutes = t.DefaultDurationMinutes,
                SubmissionCount = t.SubmissionCount,
                CreatedAtText = t.CreatedAt.ToString("dd/MM/yyyy HH:mm")
            }).ToList();

            return model_Result<List<PracticeTopicListItemViewModel>>.Success(items);
        }

        public async Task<model_Result<PracticeTopicUpsertViewModel>> GetPracticeTopicDetailAsync(
            int topicId,
            UserSessionModel currentUser)
        {
            if (topicId <= 0)
            {
                return model_Result<PracticeTopicUpsertViewModel>.Fail("Mã bài thực hành không hợp lệ.");
            }

            var topic = await GetAccessibleTopicQuery(currentUser)
                .AsNoTracking()
                .Where(t => t.Id == topicId)
                .Select(t => new
                {
                    t.Id,
                    t.Grade,
                    t.AppType,
                    t.Title,
                    t.DefaultDurationMinutes,
                    t.InstructionsHtml,
                    t.InstructionFileName,
                    t.TemplateFileId,
                    t.UploadedTemplateName,
                    t.SchoolId,
                    t.SubjectId
                })
                .FirstOrDefaultAsync();

            if (topic == null)
            {
                return model_Result<PracticeTopicUpsertViewModel>.Fail("Không tìm thấy chủ đề thực hành.");
            }

            return model_Result<PracticeTopicUpsertViewModel>.Success(new PracticeTopicUpsertViewModel
            {
                Id = topic.Id,
                Grade = topic.Grade,
                AppType = topic.AppType,
                Title = topic.Title,
                DefaultDurationMinutes = topic.DefaultDurationMinutes,
                InstructionsHtml = itexam_v2.Helpers.Security.RichTextHtml.Sanitize(topic.InstructionsHtml),
                InstructionFileName = topic.InstructionFileName,
                TemplateFileName = topic.UploadedTemplateName ?? topic.TemplateFileId,
                SchoolId = topic.SchoolId,
                SubjectId = topic.SubjectId
            });
        }

        internal static IQueryable<PracticeTopic> InstructionTopicsForViewer(IQueryable<PracticeTopic> topics,
            UserSessionModel currentUser, IEnumerable<int> subjectIds)
        {
            if (currentUser?.IsStudent == true && currentUser.Grade.HasValue)
            {
                var grade = currentUser.Grade.Value;
                return AccessScopeService.PracticeTopicsInSchool(topics, currentUser.SchoolId)
                    .Where(t => t.IsPublished && t.Grade == grade);
            }
            return AccessScopeService.PracticeTopicsForStaff(topics, currentUser, subjectIds);
        }

        public async Task<Stream> OpenInstructionPdfAsync(int topicId, UserSessionModel currentUser)
        {
            var subjectIds = currentUser?.IsTeacher == true ? (IEnumerable<int>)_accessScope.GetTeachingSubjectIds(currentUser) : Array.Empty<int>();
            string fileId = await InstructionTopicsForViewer(_db.PracticeTopics.AsNoTracking(), currentUser, subjectIds)
                .Where(t => t.Id == topicId).Select(t => t.InstructionFileId).FirstOrDefaultAsync();
            return string.IsNullOrWhiteSpace(fileId) ? null : await _instructionStorage.OpenInstructionPdfAsync(fileId);
        }

        public async Task<model_Result<int>> SavePracticeTopicAsync(PracticeTopicUpsertViewModel model, UserSessionModel currentUser,
            Stream instructionFile = null, string instructionFileName = null, Stream templateFile = null, string templateFileName = null)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin) ||
                (currentUser.IsTeacher && !currentUser.SchoolId.HasValue))
            {
                return model_Result<int>.Fail("Chỉ Giáo viên hoặc Quản trị viên mới có quyền quản lý bài thực hành.");
            }

            if (model == null || string.IsNullOrWhiteSpace(model.Title))
            {
                return model_Result<int>.Fail("Vui lòng nhập đầy đủ tiêu đề bài thực hành.");
            }

            if (!Enum.IsDefined(typeof(WorkspaceAppType), model.AppType))
            {
                return model_Result<int>.Fail("Vui lòng chọn ứng dụng thực hành hợp lệ.");
            }

            if (!itexam_v2.Helpers.Security.RichTextHtml.TrySanitize(model.InstructionsHtml, out string cleanInstructions))
                return model_Result<int>.Fail("Nội dung hướng dẫn quá lớn hoặc không hợp lệ.");
            model.InstructionsHtml = model.InstructionsHtml == null ? null : cleanInstructions;
            string cleanTitle = model.Title.Trim();
            int duration = (model.DefaultDurationMinutes < 5 || model.DefaultDurationMinutes > 180)
                ? 45
                : model.DefaultDurationMinutes;

            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                return await SaveTopicFilesAsync(model, currentUser, instructionFile, instructionFileName, templateFile,
                    templateFileName, cleanTitle, duration, transaction.Commit);
            }
        }

        private async Task<model_Result<int>> SaveTopicFilesAsync(PracticeTopicUpsertViewModel model, UserSessionModel currentUser,
            Stream instructionFile, string instructionFileName, Stream templateFile, string templateFileName,
            string cleanTitle, int duration, Action commit)
        {
            PracticeTopic existing = null;
            if (model.Id.HasValue && model.Id.Value > 0)
            {
                int editId = model.Id.Value;
                existing = await GetAccessibleTopicQuery(currentUser).FirstOrDefaultAsync(t => t.Id == editId);
                if (existing == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy bài thực hành cần cập nhật.");
                }
            }

            int? schoolId = ResolveTopicSchoolId(currentUser, existing?.SchoolId, model.SchoolId);
            if (!schoolId.HasValue || (schoolId != existing?.SchoolId && !await _db.Schools.AnyAsync(s => s.Id == schoolId)))
            {
                return model_Result<int>.Fail("Vui lòng chọn một trường hợp lệ. Không thể chuyển bài đã gán trường sang trường khác.");
            }

            int subjectId = existing?.SubjectId ?? model.SubjectId ?? _accessScope.GetEffectiveTeacherSubjectId(currentUser);
            if (existing == null && !_accessScope.CanModifyTeachingMaterial(currentUser, schoolId, subjectId))
                return model_Result<int>.Fail("Bạn không có quyền tạo bài thực hành cho môn học này.");

            if (instructionFile == null && string.IsNullOrWhiteSpace(existing?.InstructionFileId) && string.IsNullOrWhiteSpace(model.InstructionsHtml))
                return model_Result<int>.Fail("Vui lòng nhập nội dung hướng dẫn hoặc chọn tệp đề thực hành.");

            PracticeInstructionUpload upload = null;
            PracticeInstructionUpload template = null;
            try
            {
                if (instructionFile != null) upload = PracticeInstructionUpload.Read(instructionFileName, instructionFile);
                if (templateFile != null) template = PracticeTemplateFiles.Read(model.AppType, templateFileName, templateFile);
            }
            catch (InvalidDataException ex) { return model_Result<int>.Fail(ex.Message); }

            if (template == null && !model.RemoveTemplate && !string.IsNullOrWhiteSpace(existing?.TemplateFileId) &&
                existing.AppType != model.AppType)
                return model_Result<int>.Fail("Hãy gỡ hoặc thay tệp mẫu trước khi đổi ứng dụng thực hành.");

            string folderId = null;
            if (upload != null || template != null)
            {
                try
                {
                    string schoolCode = await _db.Schools.AsNoTracking().Where(s => s.Id == schoolId.Value)
                        .Select(s => s.SchoolCode).FirstOrDefaultAsync();
                    folderId = await _folders.ResolveAsync(PracticeFolderPaths.ForTemplate(schoolId.Value, schoolCode));
                }
                catch (Exception ex) when (IsInstructionStorageError(ex))
                {
                    return template != null ? TemplateStorageFailure(ex) : InstructionStorageFailure(ex);
                }
            }

            var topic = existing ?? new PracticeTopic
            {
                CreatedByUserId = currentUser.UserId,
                CreatedAt = DateTime.Now,
                SchoolId = schoolId,
                SubjectId = subjectId
            };
            topic.Grade = model.Grade;
            topic.AppType = model.AppType;
            topic.Title = cleanTitle;
            topic.DefaultDurationMinutes = duration;
            topic.InstructionsHtml = model.InstructionsHtml;
            topic.SchoolId = schoolId;

            if (existing == null)
            {
                _db.PracticeTopics.Add(topic);
                if (upload != null || template != null)
                    await _db.SaveChangesAsync();
            }

            string newTemplateId = null;
            var delete = new Func<string, Task>(_cloudProvider.DeletePrivateItemAsync);
            string previousTemplateId = template != null || model.RemoveTemplate
                ? PracticeTemplateFiles.OwnedId(topic.TemplateFileId, topic.UploadedTemplateName) : null;
            if (template != null)
            {
                try
                {
                    newTemplateId = await PracticeTemplateFiles.SaveAsync(_cloudProvider as IPracticeTemplateStorage,
                        folderId, $"[p{topic.Id}] ", template);
                }
                catch (Exception ex) when (IsInstructionStorageError(ex)) { return TemplateStorageFailure(ex); }
            }

            if (template != null || model.RemoveTemplate)
            {
                topic.TemplateFileId = newTemplateId;
                topic.UploadedTemplateName = template?.FileName;
            }

            async Task SaveAsync()
            {
                await _db.SaveChangesAsync();
                commit();
            }

            try
            {
                if (upload == null)
                    await SaveAsync();
                else
                {
                    await PracticeInstructionFileChanges.ReplaceAsync(topic.InstructionFileId,
                        () => _instructionStorage.SaveInstructionPdfAsync(folderId, upload.PdfName(topic.Id), upload.Bytes,
                            upload.SourceMimeType, upload.ConversionMimeType),
                        async fileId =>
                        {
                            topic.InstructionFileId = fileId;
                            topic.InstructionFileName = upload.FileName;
                            await SaveAsync();
                        }, delete);
                }
            }
            catch (Exception ex)
            {
                await PracticeInstructionFileChanges.DeleteAsync(newTemplateId, delete);
                if (upload != null && IsInstructionStorageError(ex)) return InstructionStorageFailure(ex);
                throw;
            }

            await PracticeTemplateFiles.DeleteUnreferencedAsync(_db, previousTemplateId, delete);
            return model_Result<int>.Success(topic.Id, existing == null ? "Đã thêm bài thực hành mới thành công!" : "Cập nhật bài thực hành thành công!");
        }

        internal static model_Result<int> TemplateStorageFailure(Exception ex)
        {
            Trace.TraceWarning("Không lưu được tệp mẫu trên Google Drive ({0}).", ex.GetType().Name);
            return model_Result<int>.Fail(DriveBusyException.IsBusy(ex) ? DriveBusyException.UserMessage : PracticeTemplateFiles.StorageFailure);
        }

        internal static bool IsInstructionStorageError(Exception ex) => ex is IOException || ex is InvalidOperationException ||
            ex is Google.GoogleApiException || ex is System.Configuration.ConfigurationErrorsException || ex is System.Net.Http.HttpRequestException;

        private static model_Result<int> InstructionStorageFailure(Exception ex)
        {
            if (DriveBusyException.IsBusy(ex)) return model_Result<int>.Fail(DriveBusyException.UserMessage);
            Trace.TraceWarning("Không lưu được tệp đề thực hành trên Google Drive ({0}).", ex.GetType().Name);
            return model_Result<int>.Fail(ex is PracticeInstructionExportTooLargeException ? ex.Message :
                "Không thể lưu hoặc chuyển tệp đề thực hành sang PDF. Vui lòng thử lại hoặc tải lên bản PDF.");
        }

        internal static int? ResolveTopicSchoolId(UserSessionModel user, int? existingSchoolId, int? selectedSchoolId)
        {
            if (user.IsAdmin && !user.SchoolId.HasValue)
            {
                return selectedSchoolId > 0 && (!existingSchoolId.HasValue || existingSchoolId == selectedSchoolId)
                    ? selectedSchoolId : null;
            }

            return user.SchoolId;
        }

        public async Task<model_Result<bool>> DeletePracticeTopicAsync(int topicId, UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<bool>.Fail("Bạn không có quyền xóa bài thực hành.");
            }

            var topic = await GetAccessibleTopicQuery(currentUser).FirstOrDefaultAsync(t => t.Id == topicId);
            if (topic == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy bài thực hành cần xóa.");
            }

            bool hasSubmissions = await _db.StudentPractices.AnyAsync(p => p.TopicId == topicId);
            if (hasSubmissions)
            {
                return model_Result<bool>.Fail("Không thể xóa bài thực hành này vì đã có học sinh tạo tệp hoặc nộp bài.");
            }

            bool isLinkedToLessons = await _db.Lessons.AnyAsync(l => l.PracticeTopicId == topicId);
            if (isLinkedToLessons)
            {
                return model_Result<bool>.Fail("Không thể xóa bài thực hành này vì đang được gắn vào bài học trong Lộ trình học. Vui lòng gỡ liên kết khỏi bài học trước khi xóa.");
            }

            _db.PracticeTopics.Remove(topic);
            await _db.SaveChangesAsync();
            await PracticeInstructionFileChanges.DeleteAsync(topic.InstructionFileId, _cloudProvider.DeletePrivateItemAsync);
            await PracticeTemplateFiles.DeleteUnreferencedAsync(_db, PracticeTemplateFiles.OwnedId(topic.TemplateFileId, topic.UploadedTemplateName),
                _cloudProvider.DeletePrivateItemAsync);

            return model_Result<bool>.Success(true, "Đã xóa bài thực hành khỏi hệ thống.");
        }
    }
}