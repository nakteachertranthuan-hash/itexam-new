using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Practices;
using Newtonsoft.Json;

namespace itexam_v2.Services.Lessons
{
    internal static class LessonScope
    {
        internal static IQueryable<PracticeTopic> SelectablePracticeTopics(IQueryable<PracticeTopic> topics,
            int? schoolId, IEnumerable<int> subjectIds, int? existingTopicId = null)
        {
            return topics.Where(p => p.IsPublished && p.SchoolId.HasValue && p.SchoolId == schoolId &&
                (p.Id == existingTopicId || subjectIds.Contains(p.SubjectId)));
        }

        internal static bool CanPreviewPracticeInstruction(PracticeTopic topic, UserSessionModel viewer, IEnumerable<int> subjectIds)
        {
            return !string.IsNullOrWhiteSpace(topic?.InstructionFileId) && PracticeWorkspaceService.InstructionTopicsForViewer(
                new[] { topic }.AsQueryable(), viewer, subjectIds).Any();
        }

        internal static bool CanCreate(UserSessionModel user)
        {
            return user != null && user.IsTeacher && user.SchoolId > 0;
        }

        internal static IQueryable<Lesson> ForUser(IQueryable<Lesson> lessons, UserSessionModel user)
        {
            if (user == null || (!user.IsTeacher && !user.IsStudent))
                return lessons.Where(l => false);

            var schoolId = user.SchoolId;
            return schoolId > 0 ? lessons.Where(l => l.SchoolId == schoolId) : lessons.Where(l => false);
        }

        internal static IQueryable<Lesson> ForStudent(IQueryable<Lesson> lessons, UserSessionModel student)
        {
            if (student == null || !student.IsStudent || !student.Grade.HasValue)
                return lessons.Where(l => false);

            var grade = student.Grade.Value;
            return ForUser(lessons, student).Where(l => l.Grade == grade && l.IsPublished &&
                (l.ContentType == LessonContentType.RichText || l.ContentType == LessonContentType.InteractiveHtml ||
                 l.ContentType == LessonContentType.Video));
        }

        internal static IQueryable<Lesson> ForTeacher(IQueryable<Lesson> lessons, UserSessionModel teacher,
            IEnumerable<int> subjectIds)
        {
            if (!CanCreate(teacher))
                return lessons.Where(l => false);

            int teacherId = teacher.UserId;
            return ForUser(lessons, teacher).Where(l => l.CreatedByUserId == teacherId || subjectIds.Contains(l.SubjectId));
        }

        internal static IQueryable<Lesson> OpenForStudent(IQueryable<Lesson> lessons, UserSessionModel student)
        {
            return ForStudent(lessons, student).Where(l => !l.IsLocked);
        }

        internal static IQueryable<Lesson> ManuallyCompletableForStudent(IQueryable<Lesson> lessons, UserSessionModel student)
        {
            return OpenForStudent(lessons, student).Where(l => l.ContentType == LessonContentType.RichText);
        }

        internal static IQueryable<LessonInteractivePackage> InteractivePackagesForStudent(
            IQueryable<LessonInteractivePackage> packages, IQueryable<Lesson> lessons, UserSessionModel student, int lessonId)
        {
            var allowed = OpenForStudent(lessons, student)
                .Where(l => l.Id == lessonId &&
                    (l.ContentType == LessonContentType.InteractiveHtml || l.ContentType == LessonContentType.Video));
            return packages.Where(p => allowed.Any(l => l.Id == p.LessonId))
                .OrderByDescending(p => p.Version).Take(1);
        }

        internal static IQueryable<LessonInteractivePackage> InteractivePackagesForTeacher(
            IQueryable<LessonInteractivePackage> packages, IQueryable<Lesson> lessons, UserSessionModel teacher,
            IEnumerable<int> subjects, int lessonId)
        {
            var allowed = ForTeacher(lessons, teacher, subjects)
                .Where(l => l.Id == lessonId &&
                    (l.ContentType == LessonContentType.InteractiveHtml || l.ContentType == LessonContentType.Video));
            return packages.Where(p => allowed.Any(l => l.Id == p.LessonId));
        }
    }

    /// <summary>
    /// Giao diện xử lý nghiệp vụ Học tập lý thuyết và theo dõi tiến độ học sinh.
    /// </summary>
    public interface ILessonService
    {
        Task<model_Result<List<LessonCatalogItemViewModel>>> GetLessonsForStudentAsync(UserSessionModel currentUser);
        Task<model_Result<LessonDetailViewModel>> GetLessonDetailAndTrackAsync(int lessonId, UserSessionModel currentUser);
        Task<model_Result<LessonDetailViewModel>> GetLessonDetailAsync(int lessonId, UserSessionModel currentUser);
        Task<model_Result<bool>> MarkLessonCompletedAsync(int lessonId);
        Task<model_Result<LessonQuizGradeResult>> SubmitLessonQuizAsync(LessonQuizSubmitRequest request);
        Task<model_Result<int>> SaveLessonByTeacherAsync(LessonUpsertViewModel model, LessonInteractivePackage upload = null);
        Task<model_Result<bool>> DeleteLessonByTeacherAsync(int lessonId);
        Task<model_Result<bool>> SetLessonAvailabilityAsync(int lessonId, bool isPublished, bool isLocked);
        Task<InteractiveLessonViewerViewModel> GetInteractivePreviewAsync(int lessonId, UserSessionModel teacher);
        Task<string> GetInteractiveFrameAsync(int lessonId, int version, UserSessionModel viewer);
        Task<LessonInteractivePackage> GetInteractiveEditorPackageAsync(int lessonId, UserSessionModel teacher);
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

            int studentId = currentUser.UserId;

            var rows = await LessonScope.ForStudent(_db.Lessons.AsNoTracking(), currentUser)
                .GroupJoin(
                    _db.StudentLessons.AsNoTracking().Where(sl => sl.StudentId == studentId),
                    lesson => lesson.Id,
                    progress => progress.LessonId,
                    (lesson, progressGroup) => new
                    {
                        Lesson = lesson,
                        PracticeTopic = lesson.PracticeTopic,
                        Progress = progressGroup.FirstOrDefault()
                    })
                .OrderBy(x => x.Lesson.OrderIndex)
                .ThenBy(x => x.Lesson.Id)
                .ToListAsync();

            var lessonIds = rows.Where(r => !r.Lesson.IsLocked).Select(r => r.Lesson.Id).ToList();
            var practiceTopicIds = rows
                .Where(r => !r.Lesson.IsLocked && r.Lesson.PracticeTopicId.HasValue)
                .Select(r => r.Lesson.PracticeTopicId.Value)
                .Distinct()
                .ToList();

            var practicesByTopic = practiceTopicIds.Count > 0
                ? (await _db.StudentPractices.AsNoTracking()
                    .Where(sp => sp.StudentId == studentId && sp.TopicId.HasValue && practiceTopicIds.Contains(sp.TopicId.Value))
                    .ToListAsync())
                    .GroupBy(sp => sp.TopicId.Value)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAt).First())
                : new Dictionary<int, StudentPractice>();

            var quizAttemptsByLesson = lessonIds.Count > 0
                ? (await _db.StudentLessonQuizAttempts.AsNoTracking()
                    .Where(qa => qa.StudentId == studentId && lessonIds.Contains(qa.LessonId))
                    .ToListAsync())
                    .GroupBy(qa => qa.LessonId)
                    .ToDictionary(g => g.Key, g => g.ToList())
                : new Dictionary<int, List<StudentLessonQuizAttempt>>();

            var resultList = new List<LessonCatalogItemViewModel>(rows.Count);
            foreach (var r in rows)
            {
                var l = r.Lesson;
                var pt = r.PracticeTopic;
                var theoryStatus = r.Progress != null ? r.Progress.Status : LearningStatus.NotStarted;
                if (l.IsLocked)
                {
                    resultList.Add(new LessonCatalogItemViewModel
                    {
                        LessonId = l.Id,
                        Grade = l.Grade,
                        OrderIndex = l.OrderIndex,
                        Title = l.Title,
                        Summary = l.Summary,
                        Status = theoryStatus,
                        IsLocked = true
                    });
                    continue;
                }

                bool quizUnavailable = !LessonLearningPath.TryParseStoredQuiz(l.QuizQuestionsJson, out var quizQuestions);
                bool hasPractice = l.PracticeTopicId.HasValue
                    && pt != null
                    && pt.IsPublished
                    && pt.Grade == l.Grade
                    && pt.SchoolId.HasValue
                    && currentUser.SchoolId.HasValue
                    && pt.SchoolId.Value == currentUser.SchoolId.Value;

                StudentPractice sp = null;
                if (hasPractice)
                {
                    practicesByTopic.TryGetValue(l.PracticeTopicId.Value, out sp);
                }

                quizAttemptsByLesson.TryGetValue(l.Id, out var attempts);
                int attemptsCount = attempts?.Count ?? 0;
                decimal? bestScore = attemptsCount > 0 ? (decimal?)attempts.Max(a => a.Score) : null;
                decimal passScore = l.QuizPassScore > 0m ? l.QuizPassScore : LessonLearningPath.DefaultPassScore;
                bool quizPassed = attemptsCount > 0 && bestScore.HasValue && bestScore.Value >= passScore;

                var eval = LessonLearningPath.EvaluateLessonProgress(
                    theoryStatus,
                    hasPractice,
                    sp != null ? (PracticeStatus?)sp.Status : null,
                    sp?.Score,
                    quizQuestions.Count > 0,
                    attemptsCount,
                    bestScore,
                    passScore);

                resultList.Add(new LessonCatalogItemViewModel
                {
                    LessonId = l.Id,
                    Grade = l.Grade,
                    OrderIndex = l.OrderIndex,
                    Title = l.Title,
                    Summary = l.Summary,
                    Status = theoryStatus,
                    LastAccessedAt = r.Progress != null ? (DateTime?)r.Progress.LastAccessedAt : null,
                    CompletedAt = r.Progress != null ? r.Progress.CompletedAt : null,
                    PracticeTopicId = hasPractice ? l.PracticeTopicId : null,
                    PracticeTopicTitle = hasPractice ? pt.Title : null,
                    PracticeAppType = hasPractice ? (WorkspaceAppType?)pt.AppType : null,
                    StudentPracticeStatus = sp != null ? (PracticeStatus?)sp.Status : null,
                    StudentPracticeScore = sp?.Score,
                    QuizQuestionCount = quizQuestions.Count,
                    QuizUnavailable = quizUnavailable,
                    QuizPassScore = passScore,
                    QuizAttemptsCount = attemptsCount,
                    BestQuizScore = bestScore,
                    QuizPassed = quizPassed,
                    NeedsReview = eval.NeedsReview,
                    ReviewReason = eval.ReviewReason,
                    RecommendedStep = eval.RecommendedStep,
                    NextStepLabel = eval.NextStepLabel
                });
            }

            return model_Result<List<LessonCatalogItemViewModel>>.Success(resultList);
        }

        // =====================================================================
        // 2. XEM CHI TIẾT BÀI HỌC & TỰ ĐỘNG GHI NHẬN LỊCH SỬ TRUY CẬP
        // =====================================================================
        public Task<model_Result<LessonDetailViewModel>> GetLessonDetailAndTrackAsync(int lessonId, UserSessionModel currentUser) =>
            LoadLessonDetailAsync(lessonId, currentUser, trackVisit: true);

        public Task<model_Result<LessonDetailViewModel>> GetLessonDetailAsync(int lessonId, UserSessionModel currentUser) =>
            LoadLessonDetailAsync(lessonId, currentUser, trackVisit: false);

        private async Task<model_Result<LessonDetailViewModel>> LoadLessonDetailAsync(int lessonId, UserSessionModel currentUser, bool trackVisit)
        {
            if (currentUser == null)
            {
                return model_Result<LessonDetailViewModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Vui lòng đăng nhập.");
            }

            IEnumerable<int> subjectIds = currentUser.IsStudent ? Array.Empty<int>() :
                new AccessScopeService(_db).GetTeachingSubjectIds(currentUser).AsEnumerable();
            var lessons = currentUser.IsStudent
                ? LessonScope.OpenForStudent(_db.Lessons.AsNoTracking(), currentUser)
                : LessonScope.ForTeacher(_db.Lessons.AsNoTracking(), currentUser, subjectIds);
            var lesson = await lessons
                .Include(l => l.PracticeTopic)
                .FirstOrDefaultAsync(l => l.Id == lessonId);

            if (lesson == null)
            {
                return model_Result<LessonDetailViewModel>.Fail("Không tìm thấy bài học hoặc bài học chưa được mở cho em.");
            }

            int? interactiveVersion = null;
            if (lesson.ContentType == LessonContentType.Video ||
                (currentUser.IsStudent && lesson.ContentType == LessonContentType.InteractiveHtml))
            {
                var packages = currentUser.IsStudent ? StudentPackages(lessonId, currentUser) : TeacherPackages(lessonId, currentUser)
                    .OrderByDescending(p => p.Version).Take(1);
                interactiveVersion = await packages.Select(p => (int?)p.Version).FirstOrDefaultAsync();
                if (!interactiveVersion.HasValue)
                    return model_Result<LessonDetailViewModel>.Fail("Bài học chưa có nội dung tương tác.");
            }

            LearningStatus currentStatus = LearningStatus.NotStarted;
            DateTime? completedAt = null;

            // Record visits only for explicit CSRF-protected student navigation.
            // A refresh, preview, prefetch or GET link must not modify progress.
            if (currentUser.IsStudent)
            {
                var query = trackVisit ? (IQueryable<StudentLesson>)_db.StudentLessons : _db.StudentLessons.AsNoTracking();
                var studentLesson = await query.FirstOrDefaultAsync(sl => sl.LessonId == lessonId && sl.StudentId == currentUser.UserId);
                if (trackVisit)
                {
                    var isFirstVisit = studentLesson == null;
                    studentLesson = RecordLessonVisit(studentLesson, lessonId, currentUser.UserId, DateTime.Now);
                    if (isFirstVisit)
                        _db.StudentLessons.Add(studentLesson);
                    await _db.SaveChangesAsync();
                }
                if (studentLesson != null)
                {
                    currentStatus = studentLesson.Status;
                    completedAt = studentLesson.CompletedAt;
                }
            }

            // Tìm ID bài học trước và bài học tiếp theo trong cùng Khối để làm nút điều hướng
            var siblingIds = await lessons
                .Where(l => l.Grade == lesson.Grade && l.IsPublished)
                .OrderBy(l => l.OrderIndex)
                .ThenBy(l => l.Id)
                .Select(l => l.Id)
                .ToListAsync();

            int currentIndex = siblingIds.IndexOf(lesson.Id);
            int? prevId = currentIndex > 0 ? (int?)siblingIds[currentIndex - 1] : null;
            int? nextId = (currentIndex >= 0 && currentIndex < siblingIds.Count - 1) ? (int?)siblingIds[currentIndex + 1] : null;

            bool quizUnavailable = !LessonLearningPath.TryParseStoredQuiz(lesson.QuizQuestionsJson, out var quizQuestions);
            decimal passScore = lesson.QuizPassScore > 0m ? lesson.QuizPassScore : LessonLearningPath.DefaultPassScore;
            bool hasPractice = lesson.PracticeTopicId.HasValue
                && lesson.PracticeTopic != null
                && lesson.PracticeTopic.IsPublished
                && lesson.PracticeTopic.Grade == lesson.Grade
                && lesson.PracticeTopic.SchoolId.HasValue
                && (!currentUser.SchoolId.HasValue || lesson.PracticeTopic.SchoolId.Value == currentUser.SchoolId.Value);

            int? studentPracticeId = null;
            bool studentPracticeIsLocked = false;
            PracticeStatus? studentPracticeStatus = null;
            decimal? studentPracticeScore = null;
            int quizAttemptsCount = 0;
            decimal? bestQuizScore = null;
            decimal? latestQuizScore = null;
            bool quizPassed = false;
            bool needsReview = false;
            string reviewReason = null;

            if (currentUser.IsStudent)
            {
                if (hasPractice)
                {
                    var sp = await _db.StudentPractices.AsNoTracking()
                        .Where(p => p.StudentId == currentUser.UserId && p.TopicId == lesson.PracticeTopicId.Value)
                        .OrderByDescending(p => p.CreatedAt)
                        .FirstOrDefaultAsync();
                    if (sp != null)
                    {
                        studentPracticeId = sp.Id;
                        studentPracticeStatus = sp.Status;
                        studentPracticeScore = sp.Score;
                        studentPracticeIsLocked = sp.Status == PracticeStatus.Graded
                            || (sp.Status == PracticeStatus.Submitted && sp.AccessMode == WorkspaceAccessMode.AnyoneViewOnly);
                    }
                }

                var attempts = await _db.StudentLessonQuizAttempts.AsNoTracking()
                    .Where(a => a.LessonId == lesson.Id && a.StudentId == currentUser.UserId)
                    .OrderByDescending(a => a.SubmittedAt)
                    .ToListAsync();

                quizAttemptsCount = attempts.Count;
                if (quizAttemptsCount > 0)
                {
                    bestQuizScore = attempts.Max(a => a.Score);
                    latestQuizScore = attempts[0].Score;
                    quizPassed = bestQuizScore.Value >= passScore;
                }

                var eval = LessonLearningPath.EvaluateLessonProgress(
                    currentStatus,
                    hasPractice,
                    studentPracticeStatus,
                    studentPracticeScore,
                    quizQuestions.Count > 0,
                    quizAttemptsCount,
                    bestQuizScore,
                    passScore);

                needsReview = eval.NeedsReview;
                reviewReason = eval.ReviewReason;
            }

            var detailVm = new LessonDetailViewModel
            {
                LessonId = lesson.Id,
                Grade = lesson.Grade,
                OrderIndex = lesson.OrderIndex,
                Title = lesson.Title,
                Summary = lesson.Summary,
                ContentHtml = lesson.ContentHtml,
                ContentType = lesson.ContentType,
                InteractiveVersion = interactiveVersion,
                Status = currentStatus,
                CompletedAt = completedAt,
                PreviousLessonId = prevId,
                NextLessonId = nextId,
                PracticeTopicId = hasPractice ? lesson.PracticeTopicId : null,
                PracticeTopicTitle = hasPractice ? lesson.PracticeTopic.Title : null,
                PracticeInstructionsHtml = hasPractice ? LessonLearningPath.SanitizePracticeHtml(lesson.PracticeTopic.InstructionsHtml) : null,
                HasPracticeInstructionFile = hasPractice && LessonScope.CanPreviewPracticeInstruction(lesson.PracticeTopic, currentUser, subjectIds),
                PracticeAppType = hasPractice ? (WorkspaceAppType?)lesson.PracticeTopic.AppType : null,
                StudentPracticeId = studentPracticeId,
                StudentPracticeIsLocked = studentPracticeIsLocked,
                StudentPracticeStatus = studentPracticeStatus,
                StudentPracticeScore = studentPracticeScore,
                QuizPassScore = passScore,
                QuizQuestions = LessonLearningPath.ToStudentQuestions(quizQuestions),
                QuizVersionToken = currentUser.IsStudent && !quizUnavailable && quizQuestions.Count > 0
                    ? LessonQuizVersion.Issue(currentUser.UserId, currentUser.SchoolId.Value, lesson.Id,
                        lesson.QuizQuestionsJson, lesson.QuizPassScore) : null,
                QuizUnavailable = quizUnavailable,
                QuizAttemptsCount = quizAttemptsCount,
                BestQuizScore = bestQuizScore,
                LatestQuizScore = latestQuizScore,
                QuizPassed = quizPassed,
                NeedsReview = needsReview,
                ReviewReason = reviewReason,
                IsStudentView = currentUser.IsStudent
            };

            return model_Result<LessonDetailViewModel>.Success(detailVm);
        }

        internal static StudentLesson RecordLessonVisit(StudentLesson progress, int lessonId, int studentId, DateTime now)
        {
            progress = progress ?? new StudentLesson { LessonId = lessonId, StudentId = studentId, StartedAt = now };
            progress.LastAccessedAt = now;
            if (progress.Status == LearningStatus.NotStarted)
                progress.Status = LearningStatus.Learning;
            return progress;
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

            if (!await LessonScope.ManuallyCompletableForStudent(_db.Lessons.AsNoTracking(), student).AnyAsync(l => l.Id == lessonId))
            {
                return model_Result<bool>.Fail("Không thể đánh dấu hoàn thành thủ công cho bài học này.");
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
        // 3B. HỌC SINH NỘP BÀI KIỂM TRA CUỐI BÀI HỌC ({Q1} / {Q2})
        // =====================================================================
        public async Task<model_Result<LessonQuizGradeResult>> SubmitLessonQuizAsync(LessonQuizSubmitRequest request)
        {
            if (request == null || request.LessonId <= 0 ||
                (request.Answers != null && request.Answers.Count > LessonLearningPath.MaxQuizQuestions))
            {
                return model_Result<LessonQuizGradeResult>.Fail("Dữ liệu nộp bài kiểm tra không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<LessonQuizGradeResult>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel student = verifySession.Data;
            if (!student.IsStudent)
            {
                return model_Result<LessonQuizGradeResult>.Fail("Chỉ tài khoản Học sinh mới được nộp bài kiểm tra cuối bài.");
            }

            if (!LessonQuizVersion.HasTokenShape(request.QuizVersionToken))
                return model_Result<LessonQuizGradeResult>.Fail("Phiên bản bài kiểm tra không hợp lệ. Hãy tải lại bài học trước khi nộp.");

            // Do not acquire an update lock for a lesson outside the pupil's scope.
            if (!await LessonScope.OpenForStudent(_db.Lessons.AsNoTracking(), student)
                .AnyAsync(l => l.Id == request.LessonId))
                return model_Result<LessonQuizGradeResult>.Fail("Bài học không tồn tại hoặc không thuộc khối lớp của bạn.");

            int? previousTimeout = _db.Database.CommandTimeout;
            try
            {
                _db.Database.CommandTimeout = 10;
                using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
                {
                    // Same lock order as teacher quiz writes (lesson first, attempts second).
                    // Scope is re-evaluated after the row lock; no external call inside.
                    await LockLessonForQuizAsync(request.LessonId);
                    var lesson = await LessonScope.OpenForStudent(_db.Lessons.AsNoTracking(), student)
                        .FirstOrDefaultAsync(l => l.Id == request.LessonId);

                    if (lesson == null)
                    {
                        return model_Result<LessonQuizGradeResult>.Fail("Bài học không tồn tại hoặc không thuộc khối lớp của bạn.");
                    }

                    if (!LessonLearningPath.TryParseStoredQuiz(lesson.QuizQuestionsJson, out var questions))
                        return model_Result<LessonQuizGradeResult>.Fail("Câu hỏi kiểm tra lịch sử cần giáo viên xác minh; chưa chấm hoặc ghi kết quả.");
                    if (questions.Count == 0)
                    {
                        return model_Result<LessonQuizGradeResult>.Fail("Bài học này chưa có câu hỏi kiểm tra.");
                    }

                    if (!LessonQuizVersion.Matches(request.QuizVersionToken, student.UserId, student.SchoolId.Value,
                        lesson.Id, lesson.QuizQuestionsJson, lesson.QuizPassScore))
                        return model_Result<LessonQuizGradeResult>.Fail("Bài kiểm tra đã thay đổi hoặc phiên bản không hợp lệ. Hãy tải lại bài học trước khi nộp.");

                    if (!LessonLearningPath.ValidSubmittedQuizAnswers(questions, request.Answers))
                        return model_Result<LessonQuizGradeResult>.Fail("Câu trả lời có mã câu hỏi hoặc phương án trùng/không hợp lệ. Hãy tải lại bài học.");
                    decimal passScore = lesson.QuizPassScore > 0m ? lesson.QuizPassScore : LessonLearningPath.DefaultPassScore;
                    var graded = LessonLearningPath.GradeQuiz(questions, request.Answers, passScore);

                    int previousAttempts = await _db.StudentLessonQuizAttempts
                        .CountAsync(a => a.LessonId == lesson.Id && a.StudentId == student.UserId);

                    var attempt = new StudentLessonQuizAttempt
                    {
                        LessonId = lesson.Id,
                        StudentId = student.UserId,
                        AttemptNumber = previousAttempts + 1,
                        AnswersJson = JsonConvert.SerializeObject(request.Answers ?? new List<LessonQuizAnswerInput>()),
                        CorrectCount = graded.CorrectCount,
                        TotalQuestions = graded.TotalQuestions,
                        Score = graded.Score,
                        IsPassed = graded.IsPassed,
                        SubmittedAt = DateTime.Now
                    };
                    _db.StudentLessonQuizAttempts.Add(attempt);
                    await _db.SaveChangesAsync();

                    transaction.Commit();
                    graded.AttemptId = attempt.Id;
                    graded.AttemptNumber = attempt.AttemptNumber;
                    return model_Result<LessonQuizGradeResult>.Success(graded, graded.RecommendationMessage);
                }
            }
            catch (Exception ex) when (IsQuizConcurrencyFailure(ex))
            {
                return model_Result<LessonQuizGradeResult>.Fail("Bài kiểm tra đang được cập nhật. Hãy tải lại bài học và thử lại.");
            }
            finally { _db.Database.CommandTimeout = previousTimeout; }
        }

        // =====================================================================
        // 4. GIÁO VIÊN / ADMIN THÊM MỚI HOẶC CẬP NHẬT BÀI HỌC HTML
        // =====================================================================
        public async Task<model_Result<int>> SaveLessonByTeacherAsync(LessonUpsertViewModel model, LessonInteractivePackage upload = null)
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
            if (!LessonScope.CanCreate(currentUser))
            {
                return model_Result<int>.Fail("Bạn không có quyền biên soạn bài học.");
            }

            var scope = new AccessScopeService(_db);
            var subjects = scope.GetTeachingSubjectIds(currentUser);
            Lesson entity = null;
            if (model.Id.HasValue)
            {
                entity = await LessonScope.ForTeacher(_db.Lessons, currentUser, subjects)
                    .FirstOrDefaultAsync(l => l.Id == model.Id.Value);
                if (entity == null)
                    return model_Result<int>.Fail("Không tìm thấy bài học cần chỉnh sửa.");
            }

            // A malformed historical quiz cannot be safely reconstructed by the UI.
            // Do not interpret its empty editor or any replacement as an instruction to
            // clear the old quiz and delete its previous attempts; require separate review.
            if (entity != null && !LessonLearningPath.TryParseStoredQuiz(entity.QuizQuestionsJson, out _))
                return model_Result<int>.Fail("Câu hỏi kiểm tra lịch sử cần giáo viên xác minh riêng. Bài học và kết quả cũ chưa thay đổi.");

            int subjectId = entity?.SubjectId ?? model.SubjectId ?? scope.GetEffectiveTeacherSubjectId(currentUser);
            if (entity == null && !subjects.Contains(subjectId))
                return model_Result<int>.Fail("Bạn không có quyền soạn bài học cho môn học này.");

            var contentType = model.ContentType;
            if (entity != null && entity.ContentType != contentType)
                return model_Result<int>.Fail("Không thể đổi loại của bài học đã lưu.");

            LessonInteractivePackage nextPackage = null;
            string contentHtml;
            switch (contentType)
            {
                case LessonContentType.RichText:
                    if (string.IsNullOrWhiteSpace(model.ContentHtml))
                        return model_Result<int>.Fail("Nội dung bài học không được để trống.");
                    if (!itexam_v2.Helpers.Security.RichTextHtml.TrySanitize(model.ContentHtml, out contentHtml) ||
                        string.IsNullOrWhiteSpace(contentHtml))
                        return model_Result<int>.Fail("Nội dung HTML quá lớn hoặc không hợp lệ.");
                    break;
                case LessonContentType.InteractiveHtml:
                    var latest = entity == null ? null : await LatestPackage(entity.Id)
                        .Select(p => new { p.Id, p.Version, HasCheckpoints = p.Checkpoints.Any() }).FirstOrDefaultAsync();
                    nextPackage = upload;
                    if (model.InteractiveCheckpointsJson != null)
                    {
                        if (upload != null || latest == null || latest.Version != model.InteractiveVersion)
                            return model_Result<int>.Fail("Hãy nạp lại phiên bản hiện tại trước khi sửa checkpoint.");
                        if (!InteractiveLessonContent.TryParseCheckpoints(model.InteractiveCheckpointsJson, out var checkpoints, out var error))
                            return model_Result<int>.Fail(error);
                        var currentKeys = await _db.LessonInteractiveCheckpoints.AsNoTracking()
                            .Where(c => c.PackageId == latest.Id).Select(c => c.Key).ToListAsync();
                        if (!InteractiveLessonContent.HasSameCheckpointKeys(currentKeys, checkpoints))
                            return model_Result<int>.Fail(InteractiveLessonContent.CheckpointKeyChangeError);

                        var previous = await _db.LessonInteractivePackages.AsNoTracking().Where(p => p.Id == latest.Id)
                            .Select(p => new { p.Html, p.Sha256, p.SizeBytes }).FirstOrDefaultAsync();
                        if (previous == null)
                            return model_Result<int>.Fail("Không tìm thấy phiên bản đang sửa.");
                        nextPackage = new LessonInteractivePackage
                        {
                            Html = previous.Html,
                            Sha256 = previous.Sha256,
                            SizeBytes = previous.SizeBytes,
                            Checkpoints = checkpoints
                        };
                    }

                    bool hasCheckpoints = nextPackage == null ? latest?.HasCheckpoints == true : nextPackage.Checkpoints.Count > 0;
                    if ((model.IsPublished ?? entity?.IsPublished ?? true) && !InteractiveLessonContent.CanPublish(contentType, hasCheckpoints))
                        return model_Result<int>.Fail(InteractiveLessonContent.PublishError);

                    if (nextPackage != null)
                    {
                        nextPackage.Version = (latest?.Version ?? 0) + 1;
                        nextPackage.UploadedByUserId = currentUser.UserId;
                        nextPackage.UploadedAtUtc = DateTime.UtcNow;
                    }
                    contentHtml = "<p></p>";
                    break;
                case LessonContentType.Video:
                    if (!VideoLessonContent.TryCreatePackage(model.YouTubeUrl, model.VideoQuestionsJson, out var video, out var videoError))
                        return model_Result<int>.Fail(videoError);
                    var previousVideo = entity == null ? null : await LatestPackage(entity.Id)
                        .Select(p => new { p.Version, p.Sha256 }).FirstOrDefaultAsync();
                    if (entity != null && (previousVideo == null || previousVideo.Version != model.InteractiveVersion))
                        return model_Result<int>.Fail("Hãy nạp lại phiên bản hiện tại trước khi sửa video.");
                    if (previousVideo == null || !string.Equals(previousVideo.Sha256, video.Sha256, StringComparison.Ordinal))
                    {
                        video.Version = (previousVideo?.Version ?? 0) + 1;
                        video.UploadedByUserId = currentUser.UserId;
                        video.UploadedAtUtc = DateTime.UtcNow;
                        nextPackage = video;
                    }
                    contentHtml = "<p></p>";
                    break;
                default:
                    return model_Result<int>.Fail("Loại bài học không hợp lệ.");
            }

            // Kiểm tra bài thực hành gắn kèm (nếu có)
            int? practiceTopicId = model.PracticeTopicId.HasValue && model.PracticeTopicId.Value > 0
                ? model.PracticeTopicId
                : null;
            if (practiceTopicId.HasValue)
            {
                var topic = await LessonScope.SelectablePracticeTopics(_db.PracticeTopics.AsNoTracking(),
                        currentUser.SchoolId, subjects, entity?.PracticeTopicId)
                    .FirstOrDefaultAsync(p => p.Id == practiceTopicId.Value);
                if (topic == null)
                {
                    return model_Result<int>.Fail("Bài thực hành được chọn không tồn tại hoặc không thuộc trường của bạn.");
                }
                if (topic.Grade != model.Grade)
                {
                    return model_Result<int>.Fail($"Bài thực hành '{topic.Title}' thuộc Khối {(int)topic.Grade}, không khớp Khối {(int)model.Grade} của bài học.");
                }
            }

            // Kiểm tra và chuẩn hóa câu hỏi kiểm tra nội tuyến ({Q1} / {Q2})
            if (!LessonLearningPath.ValidateAndNormalizeQuiz(
                model.QuizQuestionsJson,
                out string normalizedQuizJson,
                out _,
                out string quizError))
            {
                return model_Result<int>.Fail(quizError);
            }

            decimal passScore = model.QuizPassScore >= 1m && model.QuizPassScore <= 10m
                ? Math.Round(model.QuizPassScore, 2)
                : LessonLearningPath.DefaultPassScore;

            int? previousTimeout = _db.Database.CommandTimeout;
            try
            {
                _db.Database.CommandTimeout = 10;
                using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
                {
                    if (entity != null)
                    {
                        await LockLessonForQuizAsync(entity.Id);
                        var current = await LessonScope.ForTeacher(_db.Lessons.AsNoTracking(), currentUser, subjects)
                            .FirstOrDefaultAsync(l => l.Id == entity.Id);
                        if (current == null || current.UpdatedAt != entity.UpdatedAt ||
                            current.QuizPassScore != entity.QuizPassScore ||
                            !string.Equals(current.QuizQuestionsJson, entity.QuizQuestionsJson, StringComparison.Ordinal))
                            return model_Result<int>.Fail("Bài học vừa được cập nhật. Hãy nạp lại phiên bản hiện tại và thử lại.");

                        bool quizChanged = !string.Equals(
                            entity.QuizQuestionsJson ?? string.Empty,
                            normalizedQuizJson ?? string.Empty,
                            StringComparison.Ordinal);

                        entity.Grade = model.Grade;
                        entity.Title = model.Title.Trim();
                        entity.Summary = model.Summary?.Trim();
                        entity.ContentHtml = contentHtml;
                        entity.OrderIndex = model.OrderIndex;
                        if (model.IsPublished.HasValue)
                        {
                            entity.IsPublished = model.IsPublished.Value;
                            entity.IsLocked = entity.IsPublished && model.IsLocked;
                        }
                        entity.PracticeTopicId = practiceTopicId;
                        entity.QuizQuestionsJson = normalizedQuizJson;
                        entity.QuizPassScore = passScore;
                        entity.UpdatedAt = DateTime.Now;

                        if (quizChanged)
                        {
                            var staleAttempts = await _db.StudentLessonQuizAttempts
                                .Where(a => a.LessonId == entity.Id)
                                .ToListAsync();
                            if (staleAttempts.Count > 0)
                            {
                                _db.StudentLessonQuizAttempts.RemoveRange(staleAttempts);
                            }
                        }
                    }
                    else
                    {
                        entity = new Lesson
                        {
                            Grade = model.Grade,
                            Title = model.Title.Trim(),
                            Summary = model.Summary?.Trim(),
                            ContentHtml = contentHtml,
                            ContentType = contentType,
                            OrderIndex = model.OrderIndex,
                            IsPublished = model.IsPublished ?? true,
                            IsLocked = (model.IsPublished ?? true) && model.IsLocked,
                            PracticeTopicId = practiceTopicId,
                            QuizQuestionsJson = normalizedQuizJson,
                            QuizPassScore = passScore,
                            SchoolId = currentUser.SchoolId,
                            SubjectId = subjectId,
                            CreatedByUserId = currentUser.UserId,
                            CreatedAt = DateTime.Now
                        };
                        _db.Lessons.Add(entity);
                    }

                    if (nextPackage != null)
                    {
                        nextPackage.Lesson = entity;
                        _db.LessonInteractivePackages.Add(nextPackage);
                    }

                    try
                    {
                        await _db.SaveChangesAsync();
                    }
                    catch (DbUpdateException ex) when (nextPackage != null &&
                        ex.GetBaseException() is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
                    {
                        return model_Result<int>.Fail("Bài học vừa được cập nhật. Hãy nạp lại phiên bản hiện tại và thử lại.");
                    }
                    transaction.Commit();
                    return model_Result<int>.Success(entity.Id, "Lưu bài giảng thành công.");
                }
            }
            catch (Exception ex) when (IsQuizConcurrencyFailure(ex))
            {
                return model_Result<int>.Fail("Bài học đang được cập nhật. Hãy tải lại phiên bản hiện tại và thử lại.");
            }
            finally { _db.Database.CommandTimeout = previousTimeout; }
        }

        private async Task LockLessonForQuizAsync(int lessonId)
        {
            // Lock existing lesson before any attempt read/write. SQL UPDATE/delete
            // also conflicts with this lock, including availability changes.
            await _db.Database.SqlQuery<int>(
                "SELECT Id FROM dbo.Lessons WITH (UPDLOCK, HOLDLOCK) WHERE Id=@p0", lessonId)
                .SingleOrDefaultAsync();
        }

        private static bool IsQuizConcurrencyFailure(Exception ex)
        {
            var sql = ex.GetBaseException() as SqlException;
            return sql != null && (sql.Number == -2 || sql.Number == 1205 || sql.Number == 1222);
        }

        public Task<InteractiveLessonViewerViewModel> GetInteractivePreviewAsync(int lessonId, UserSessionModel teacher)
        {
            return TeacherPackages(lessonId, teacher).OrderByDescending(p => p.Version)
                .Select(p => new InteractiveLessonViewerViewModel
                {
                    LessonId = p.LessonId, Title = p.Lesson.Title, Version = p.Version, ContentType = p.Lesson.ContentType
                })
                .FirstOrDefaultAsync();
        }

        public Task<string> GetInteractiveFrameAsync(int lessonId, int version, UserSessionModel viewer)
        {
            var packages = viewer.IsStudent ? StudentPackages(lessonId, viewer) : TeacherPackages(lessonId, viewer);
            return packages.Where(p => p.Version == version && p.Lesson.ContentType == LessonContentType.InteractiveHtml)
                .Select(p => p.Html).FirstOrDefaultAsync();
        }

        public async Task<LessonInteractivePackage> GetInteractiveEditorPackageAsync(int lessonId, UserSessionModel teacher)
        {
            var latest = await TeacherPackages(lessonId, teacher).OrderByDescending(p => p.Version)
                .Select(p => new { p.Id, p.Version, p.YouTubeVideoId }).FirstOrDefaultAsync();
            if (latest == null)
                return null;

            var checkpoints = await _db.LessonInteractiveCheckpoints.AsNoTracking()
                .Where(c => c.PackageId == latest.Id).OrderBy(c => c.OrderIndex).ToListAsync();
            return new LessonInteractivePackage { Version = latest.Version, YouTubeVideoId = latest.YouTubeVideoId, Checkpoints = checkpoints };
        }

        private IQueryable<LessonInteractivePackage> LatestPackage(int lessonId)
        {
            return _db.LessonInteractivePackages.AsNoTracking().Where(p => p.LessonId == lessonId)
                .OrderByDescending(p => p.Version).Take(1);
        }

        private IQueryable<LessonInteractivePackage> TeacherPackages(int lessonId, UserSessionModel teacher)
        {
            var subjects = new AccessScopeService(_db).GetTeachingSubjectIds(teacher);
            return LessonScope.InteractivePackagesForTeacher(_db.LessonInteractivePackages.AsNoTracking(),
                _db.Lessons.AsNoTracking(), teacher, subjects, lessonId);
        }

        private IQueryable<LessonInteractivePackage> StudentPackages(int lessonId, UserSessionModel student)
        {
            return LessonScope.InteractivePackagesForStudent(_db.LessonInteractivePackages.AsNoTracking(),
                _db.Lessons.AsNoTracking(), student, lessonId);
        }

        public Task<model_Result<bool>> DeleteLessonByTeacherAsync(int lessonId)
        {
            return UpdateExistingLessonAsync(lessonId, lesson => _db.Lessons.Remove(lesson), "Đã xóa bài giảng.");
        }

        public Task<model_Result<bool>> SetLessonAvailabilityAsync(int lessonId, bool isPublished, bool isLocked)
        {
            return UpdateExistingLessonAsync(lessonId, lesson =>
            {
                lesson.IsPublished = isPublished;
                lesson.IsLocked = isPublished && isLocked;
                lesson.UpdatedAt = DateTime.Now;
            }, "Đã cập nhật trạng thái bài giảng.", isPublished);
        }

        private async Task<model_Result<bool>> UpdateExistingLessonAsync(int lessonId, Action<Lesson> update, string message,
            bool publishing = false)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);

            var teacher = verifySession.Data;
            if (!LessonScope.CanCreate(teacher))
                return model_Result<bool>.Fail("Bạn không có quyền quản lý bài giảng.");

            var subjects = new AccessScopeService(_db).GetTeachingSubjectIds(teacher);
            var lesson = await LessonScope.ForTeacher(_db.Lessons, teacher, subjects)
                .FirstOrDefaultAsync(l => l.Id == lessonId);
            if (lesson == null)
                return model_Result<bool>.Fail("Không tìm thấy bài giảng.");

            if (publishing && lesson.ContentType != LessonContentType.RichText)
            {
                var packages = LatestPackage(lesson.Id).Where(p => p.Checkpoints.Any());
                bool isVideo = lesson.ContentType == LessonContentType.Video;
                if (!await packages.AnyAsync(p => !isVideo || p.YouTubeVideoId != null))
                    return model_Result<bool>.Fail(isVideo ? VideoLessonContent.PublishError : InteractiveLessonContent.PublishError);
            }

            update(lesson);
            await _db.SaveChangesAsync();
            return model_Result<bool>.Success(true, message);
        }
    }
}