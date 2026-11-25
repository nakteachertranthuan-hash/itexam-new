using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Auth;

namespace itexam_v2.Services.Lessons
{
    /// <summary>
    /// Giao diện xử lý nghiệp vụ Học tập lý thuyết và theo dõi tiến độ học sinh.
    /// </summary>
    public interface ILessonService
    {
        Task<model_Result<List<LessonCatalogItemViewModel>>> GetLessonsForStudentAsync(UserSessionModel currentUser);
        Task<model_Result<LessonDetailViewModel>> GetLessonDetailAndTrackAsync(int lessonId, UserSessionModel currentUser);
        Task<model_Result<bool>> MarkLessonCompletedAsync(int lessonId);
        Task<model_Result<int>> SaveLessonByTeacherAsync(LessonUpsertViewModel model);
    }

    public class LessonService : ILessonService
    {
        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;

        public LessonService(ItExamDbContext db, IAuthVerificationService authVerificationService)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
        }

        // =====================================================================
        // 1. LẤY DANH SÁCH BÀI HỌC KÈM TIẾN ĐỘ THEO KHỐI CỦA HỌC SINH
        // =====================================================================
        public async Task<model_Result<List<LessonCatalogItemViewModel>>> GetLessonsForStudentAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
            {
                return model_Result<List<LessonCatalogItemViewModel>>.Fail("Tài khoản học sinh chưa có thông tin Khối lớp hợp lệ.");
            }

            GradeLevel targetGrade = currentUser.Grade.Value;
            int studentId = currentUser.UserId;

            // Sử dụng GroupJoin để EF6 dịch sang câu lệnh LEFT JOIN trực tiếp trên SQL Server
            var query = _db.Lessons
                .AsNoTracking()
                .Where(l => l.Grade == targetGrade && l.IsPublished)
                .GroupJoin(
                    _db.StudentLessons.AsNoTracking().Where(sl => sl.StudentId == studentId),
                    lesson => lesson.Id,
                    progress => progress.LessonId,
                    (lesson, progressGroup) => new
                    {
                        Lesson = lesson,
                        Progress = progressGroup.FirstOrDefault()
                    })
                .OrderBy(x => x.Lesson.OrderIndex)
                .ThenBy(x => x.Lesson.Id)
                .Select(x => new LessonCatalogItemViewModel
                {
                    LessonId = x.Lesson.Id,
                    Grade = x.Lesson.Grade,
                    OrderIndex = x.Lesson.OrderIndex,
                    Title = x.Lesson.Title,
                    Summary = x.Lesson.Summary,
                    Status = x.Progress != null ? x.Progress.Status : LearningStatus.NotStarted,
                    LastAccessedAt = x.Progress != null ? (DateTime?)x.Progress.LastAccessedAt : null,
                    CompletedAt = x.Progress != null ? x.Progress.CompletedAt : null
                });

            var resultList = await query.ToListAsync();
            return model_Result<List<LessonCatalogItemViewModel>>.Success(resultList);
        }

        // =====================================================================
        // 2. XEM CHI TIẾT BÀI HỌC & TỰ ĐỘNG GHI NHẬN LỊCH SỬ TRUY CẬP
        // =====================================================================
        public async Task<model_Result<LessonDetailViewModel>> GetLessonDetailAndTrackAsync(int lessonId, UserSessionModel currentUser)
        {
            if (currentUser == null)
            {
                return model_Result<LessonDetailViewModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Vui lòng đăng nhập.");
            }

            var lesson = await _db.Lessons
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == lessonId && (l.IsPublished || !currentUser.IsStudent));

            if (lesson == null)
            {
                return model_Result<LessonDetailViewModel>.Fail("Không tìm thấy bài học hoặc bài học chưa được xuất bản.");
            }

            if (!AccessScopeService.CanSchoolAdminReadMaterial(currentUser, lesson.SchoolId))
            {
                return model_Result<LessonDetailViewModel>.Fail("Bạn không có quyền xem bài giảng của trường khác.");
            }

            if (!currentUser.CanAccessGrade(lesson.Grade))
            {
                return model_Result<LessonDetailViewModel>.Fail($"Bài học này dành cho {lesson.Grade}, không thuộc khối lớp của bạn.");
            }

            LearningStatus currentStatus = LearningStatus.NotStarted;
            DateTime? completedAt = null;

            // Nếu là Học sinh, tự động ghi nhận hoặc cập nhật thời điểm truy cập bài học
            if (currentUser.IsStudent)
            {
                var studentLesson = await _db.StudentLessons
                    .FirstOrDefaultAsync(sl => sl.LessonId == lessonId && sl.StudentId == currentUser.UserId);

                if (studentLesson == null)
                {
                    studentLesson = new StudentLesson
                    {
                        LessonId = lessonId,
                        StudentId = currentUser.UserId,
                        Status = LearningStatus.Learning,
                        StartedAt = DateTime.Now,
                        LastAccessedAt = DateTime.Now
                    };
                    _db.StudentLessons.Add(studentLesson);
                }
                else
                {
                    studentLesson.LastAccessedAt = DateTime.Now;
                    if (studentLesson.Status == LearningStatus.NotStarted)
                    {
                        studentLesson.Status = LearningStatus.Learning;
                    }
                }

                await _db.SaveChangesAsync();
                currentStatus = studentLesson.Status;
                completedAt = studentLesson.CompletedAt;
            }

            // Tìm ID bài học trước và bài học tiếp theo trong cùng Khối để làm nút điều hướng
            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            var siblingIds = await _db.Lessons
                .AsNoTracking()
                .Where(l => l.Grade == lesson.Grade && l.IsPublished &&
                    (!adminSchoolId.HasValue || l.SchoolId == null || l.SchoolId == adminSchoolId))
                .OrderBy(l => l.OrderIndex)
                .ThenBy(l => l.Id)
                .Select(l => l.Id)
                .ToListAsync();

            int currentIndex = siblingIds.IndexOf(lesson.Id);
            int? prevId = currentIndex > 0 ? (int?)siblingIds[currentIndex - 1] : null;
            int? nextId = (currentIndex >= 0 && currentIndex < siblingIds.Count - 1) ? (int?)siblingIds[currentIndex + 1] : null;

            var detailVm = new LessonDetailViewModel
            {
                LessonId = lesson.Id,
                Grade = lesson.Grade,
                OrderIndex = lesson.OrderIndex,
                Title = lesson.Title,
                Summary = lesson.Summary,
                ContentHtml = lesson.ContentHtml,
                Status = currentStatus,
                CompletedAt = completedAt,
                PreviousLessonId = prevId,
                NextLessonId = nextId
            };

            return model_Result<LessonDetailViewModel>.Success(detailVm);
        }

        // =====================================================================
        // 3. HỌC SINH BẤM NÚT "HOÀN THÀNH BÀI HỌC"
        // =====================================================================
        public async Task<model_Result<bool>> MarkLessonCompletedAsync(int lessonId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel student = verifySession.Data;
            if (!student.IsStudent)
            {
                return model_Result<bool>.Fail("Chỉ tài khoản Học sinh mới cần đánh dấu hoàn thành bài học.");
            }

            var lesson = await _db.Lessons
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == lessonId && l.IsPublished);

            if (lesson == null || !student.CanAccessGrade(lesson.Grade))
            {
                return model_Result<bool>.Fail("Bài học không tồn tại hoặc không thuộc khối lớp của bạn.");
            }

            var progress = await _db.StudentLessons
                .FirstOrDefaultAsync(sl => sl.LessonId == lessonId && sl.StudentId == student.UserId);

            DateTime now = DateTime.Now;
            if (progress == null)
            {
                progress = new StudentLesson
                {
                    LessonId = lessonId,
                    StudentId = student.UserId,
                    Status = LearningStatus.Completed,
                    StartedAt = now,
                    LastAccessedAt = now,
                    CompletedAt = now
                };
                _db.StudentLessons.Add(progress);
            }
            else
            {
                progress.Status = LearningStatus.Completed;
                progress.LastAccessedAt = now;
                if (!progress.CompletedAt.HasValue)
                {
                    progress.CompletedAt = now;
                }
            }

            await _db.SaveChangesAsync();
            return model_Result<bool>.Success(true, "Chúc mừng bạn đã hoàn thành bài học này!");
        }

        // =====================================================================
        // 4. GIÁO VIÊN / ADMIN THÊM MỚI HOẶC CẬP NHẬT BÀI HỌC HTML
        // =====================================================================
        public async Task<model_Result<int>> SaveLessonByTeacherAsync(LessonUpsertViewModel model)
        {
            if (model == null)
            {
                return model_Result<int>.Fail("Dữ liệu bài học không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền biên soạn bài học.");
            }

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            Lesson entity;
            if (model.Id.HasValue && model.Id.Value > 0)
            {
                entity = await _db.Lessons.FirstOrDefaultAsync(l => l.Id == model.Id.Value);
                if (entity == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy bài học cần chỉnh sửa.");
                }

                if (!CanEditLesson(currentUser, entity.SchoolId))
                {
                    return model_Result<int>.Fail("Bạn chỉ có thể chỉnh sửa bài giảng của trường mình.");
                }

                entity.Grade = model.Grade;
                entity.Title = model.Title.Trim();
                entity.Summary = model.Summary?.Trim();
                entity.ContentHtml = model.ContentHtml;
                entity.OrderIndex = model.OrderIndex;
                entity.IsPublished = model.IsPublished;
                entity.UpdatedAt = DateTime.Now;
            }
            else
            {
                entity = new Lesson
                {
                    Grade = model.Grade,
                    Title = model.Title.Trim(),
                    Summary = model.Summary?.Trim(),
                    ContentHtml = model.ContentHtml,
                    OrderIndex = model.OrderIndex,
                    IsPublished = model.IsPublished,
                    SchoolId = adminSchoolId,
                    CreatedByUserId = currentUser.UserId,
                    CreatedAt = DateTime.Now
                };
                _db.Lessons.Add(entity);
            }

            await _db.SaveChangesAsync();
            return model_Result<int>.Success(entity.Id, "Lưu bài giảng thành công.");
        }

        internal static bool CanEditLesson(UserSessionModel currentUser, int? lessonSchoolId)
        {
            return AccessScopeService.CanSchoolAdminModifyMaterial(currentUser, lessonSchoolId) &&
                (!currentUser.IsTeacher || !lessonSchoolId.HasValue || lessonSchoolId == currentUser.SchoolId);
        }
    }
}