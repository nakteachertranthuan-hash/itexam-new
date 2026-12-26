using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Dashboard;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Lessons;
using itexam_v2.Services.Practices;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace itexam_v2.Services.Dashboard
{
    public interface IDashboardService
    {
        Task<model_Result<StudentDashboardViewModel>> GetStudentDashboardAsync(UserSessionModel currentUser);
        Task<model_Result<StudentExamHistoryViewModel>> GetStudentExamHistoryAsync(UserSessionModel currentUser, int page);
        Task<model_Result<TeacherDashboardViewModel>> GetTeacherDashboardAsync(UserSessionModel currentUser);
        Task<model_Result<AdminDashboardViewModel>> GetAdminDashboardAsync(UserSessionModel currentUser);
        Task<model_Result<int>> LockExpiredPracticesAsync();
        Task<model_Result<List<ClassExamStudentStatusItem>>> GetClassExamRosterStatusAsync(
            int classId,
            int examId,
            UserSessionModel currentUser);
        Task<model_Result<ExamResultsExportFile>> ExportExamResultsAsync(int examId, UserSessionModel currentUser, string schoolYear = null);
        Task<model_Result<List<TeacherPracticeFilterItem>>> FilterStudentPracticesAsync(
            int? classId,
            int? topicId,
            UserSessionModel currentUser);
        Task<model_Result<int>> CountOpenPracticesAsync(int classId, int topicId, UserSessionModel currentUser);
        Task<model_Result<PracticeCollectionResult>> LockOpenPracticesByClassAndTopicAsync(
            int classId,
            int topicId,
            UserSessionModel currentUser);
    }

    public class DashboardService : IDashboardService
    {
        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IPracticeFileStorage _cloudProvider;
        private readonly IAccessScopeService _accessScope;

        public DashboardService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IPracticeFileStorage cloudProvider,
            IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _cloudProvider = cloudProvider ?? throw new ArgumentNullException(nameof(cloudProvider));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        // =====================================================================
        // 1. DASHBOARD HỌC SINH (THEO ĐÚNG KHỐI LỚP & TRƯỜNG HIỆN TẠI)
        // =====================================================================
        public async Task<model_Result<StudentDashboardViewModel>> GetStudentDashboardAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
            {
                return model_Result<StudentDashboardViewModel>.Fail("Chưa có thông tin Khối lớp của học sinh.");
            }

            int studentId = currentUser.UserId;
            GradeLevel grade = currentUser.Grade.Value;
            int? studentSchoolId = currentUser.SchoolId;
            DateTime now = DateTime.Now;

            var userRecord = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == studentId)
                .Select(u => new
                {
                    HasPassword = u.PasswordHash != null && u.PasswordHash != "",
                    HasGoogle = u.UserLogins.Any(l => l.Provider == AuthProviderType.Google)
                })
                .FirstOrDefaultAsync();

            var vm = new StudentDashboardViewModel
            {
                FullName = currentUser.FullName,
                Username = currentUser.Username,
                Email = currentUser.Email,
                SchoolName = currentUser.SchoolName,
                ClassName = currentUser.ClassName,
                Grade = grade,
                HasLocalPassword = userRecord != null && userRecord.HasPassword,
                IsGoogleLinked = userRecord != null && userRecord.HasGoogle
            };

            // Thống kê Bài học lý thuyết theo Khối & Trường
            var visibleLessons = LessonScope.ForStudent(_db.Lessons.AsNoTracking(), currentUser);
            vm.TotalLessonsInGrade = await visibleLessons.CountAsync();

            vm.CompletedLessonsCount = await _db.StudentLessons
                .AsNoTracking()
                .CountAsync(sl => sl.StudentId == studentId &&
                                  sl.Status == LearningStatus.Completed &&
                                  visibleLessons.Any(l => l.Id == sl.LessonId));

            // Thống kê Thực hành Cloud theo Khối & Trường
            vm.TotalPracticeTopicsInGrade = await AccessScopeService.PracticeTopicsInSchool(_db.PracticeTopics.AsNoTracking(), studentSchoolId)
                .CountAsync(t => t.Grade == grade && t.IsPublished);

            vm.SubmittedPracticesCount = await _db.StudentPractices
                .AsNoTracking()
                .CountAsync(p => p.StudentId == studentId && p.Status != PracticeStatus.InProgress);

            // Thống kê Kiểm tra theo Khối & Trường
            var visibleExams = ExamWorkflowService.VisibleStudentExams(_db.Exams.AsNoTracking(), currentUser);
            vm.TotalExamsInGrade = await visibleExams.CountAsync();

            var ownAttempts = _db.ExamAttempts.AsNoTracking().Where(a => a.StudentId == studentId);
            vm.HasUnresolvedOpenExam = await ownAttempts.AnyAsync(a =>
                a.Status == ExamAttemptStatus.Doing && a.Exam.SchoolId == null);
            var scopedAttempts = studentSchoolId.HasValue
                ? ownAttempts.Where(a => a.Exam.SchoolId == studentSchoolId)
                : ownAttempts.Where(a => false);
            var submittedAttempts = ExamWorkflowService.StudentFinalizedAttempts(_db.ExamAttempts.AsNoTracking(), currentUser);
            var scopedSubmissions = submittedAttempts.Where(a => studentSchoolId.HasValue && a.Exam.SchoolId == studentSchoolId);

            vm.CompletedExamsCount = await ExamWorkflowService.CompletedVisibleExamIds(ownAttempts, visibleExams, studentId)
                .CountAsync();

            vm.AverageExamScore = await scopedSubmissions.Where(a => a.Exam.AllowStudentViewResult)
                .AverageAsync(a => (decimal?)a.TotalScore);

            var activeAttempt = await scopedAttempts
                .Where(a => a.Exam.IsPublished && a.Exam.Grade == grade &&
                    a.Status == ExamAttemptStatus.Doing && a.ExpiresAt > now)
                .Select(a => new
                {
                    a.ExamId,
                    ExamTitle = a.Exam.Title,
                    a.ExpiresAt
                })
                .FirstOrDefaultAsync();

            if (activeAttempt != null)
            {
                vm.ActiveExamId = activeAttempt.ExamId;
                vm.ActiveExamTitle = activeAttempt.ExamTitle;
                vm.ActiveExamExpiresAt = activeAttempt.ExpiresAt;
            }

            vm.RecentAttempts = await StudentExamHistoryPage(_db.ExamAttempts.AsNoTracking(), currentUser, 0, 5).ToListAsync();

            vm.RecentPractices = await _db.StudentPractices
                .AsNoTracking()
                .Where(p => p.StudentId == studentId)
                .OrderByDescending(p => p.CreatedAt)
                .Take(5)
                .Select(p => new RecentPracticeItem
                {
                    PracticeId = p.Id,
                    TopicId = p.TopicId,
                    PracticeTitle = p.PracticeTitle,
                    AppType = p.AppType,
                    AccessMode = p.AccessMode,
                    Status = p.Status,
                    CreatedAt = p.CreatedAt,
                    Score = p.Score,
                    TeacherFeedback = p.TeacherFeedback
                })
                .ToListAsync();

            return model_Result<StudentDashboardViewModel>.Success(vm);
        }

        public async Task<model_Result<StudentExamHistoryViewModel>> GetStudentExamHistoryAsync(UserSessionModel currentUser, int page)
        {
            if (currentUser == null || !currentUser.IsStudent)
                return model_Result<StudentExamHistoryViewModel>.Fail("Chỉ học sinh được xem lịch sử kiểm tra của mình.");

            const int pageSize = 20;
            page = Math.Min(Math.Max(1, page), int.MaxValue / pageSize);
            var attempts = await StudentExamHistoryPage(_db.ExamAttempts.AsNoTracking(), currentUser,
                (page - 1) * pageSize, pageSize + 1).ToListAsync();
            return model_Result<StudentExamHistoryViewModel>.Success(new StudentExamHistoryViewModel
            {
                Page = page,
                Attempts = attempts.Take(pageSize).ToList(),
                HasNextPage = attempts.Count > pageSize
            });
        }

        internal static IQueryable<RecentExamAttemptItem> StudentExamHistoryPage(
            IQueryable<ExamAttempt> attempts, UserSessionModel student, int offset, int limit)
        {
            var schoolId = student.SchoolId;
            return ExamWorkflowService.StudentFinalizedAttempts(attempts, student)
                .OrderByDescending(a => a.SubmitTime).ThenByDescending(a => a.Id)
                .Skip(offset).Take(limit)
                .Select(a => new RecentExamAttemptItem
                {
                    AttemptId = a.Id,
                    ExamId = schoolId.HasValue && a.Exam.SchoolId == schoolId ? a.ExamId : 0,
                    ExamTitle = schoolId.HasValue && a.Exam.SchoolId == schoolId ? a.Exam.Title : "Biên nhận nộp bài",
                    TotalScore = a.Exam.AllowStudentViewResult ? (decimal?)a.TotalScore : null,
                    Status = a.Status,
                    StartTime = a.StartTime,
                    SubmitTime = a.SubmitTime
                });
        }

        // =====================================================================
        // 2. DASHBOARD GIÁO VIÊN (PHẠM VI LỚP PHỤ TRÁCH + TRƯỜNG + MÔN HỌC)
        // =====================================================================
        public async Task<model_Result<TeacherDashboardViewModel>> GetTeacherDashboardAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<TeacherDashboardViewModel>.Fail("Bạn không có quyền truy cập bàn làm việc của Giáo viên.");
            }

            var teacherSubjects = _accessScope.GetTeachingSubjectIds(currentUser);
            var activeAssignments = TeacherAssignments(currentUser, includeArchivedClasses: false);
            int? teacherSchoolId = currentUser.SchoolId;
            int? adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);

            var lessonQuery = LessonScope.ForTeacher(_db.Lessons.AsNoTracking(), currentUser, teacherSubjects);
            var topicQuery = AccessScopeService.PracticeTopicsForStaff(_db.PracticeTopics.AsNoTracking(), currentUser, teacherSubjects);
            var questionQuery = TeacherExamManageService.QuestionsInBankScope(_db.Questions.AsNoTracking(), currentUser)
                .Where(q => q.IsActive);
            var examQuery = AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser);

            if (!currentUser.IsAdmin)
            {
                questionQuery = questionQuery.Where(q => teacherSubjects.Contains(q.SubjectId));
                examQuery = examQuery.Where(e => teacherSubjects.Contains(e.SubjectId));
            }

            var recentPracticesQuery = PracticesInAssignedClasses(GetStaffPractices(currentUser), activeAssignments).AsNoTracking();
            var openPracticeQuery = recentPracticesQuery.Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit);

            var recentAttemptsQuery = ExamWorkflowService.OfficialSubmissions(_db.ExamAttempts.AsNoTracking());

            if (!systemAdmin)
            {
                recentAttemptsQuery = currentUser.SchoolId.HasValue
                    ? AccessScopeService.ExamAttemptsInSchool(recentAttemptsQuery, currentUser.SchoolId.Value)
                    : recentAttemptsQuery.Where(a => false);
            }
            if (currentUser.IsTeacher)
                recentAttemptsQuery = recentAttemptsQuery.Where(a => activeAssignments.Any(x =>
                    x.ClassId == (a.ClassId ?? a.Student.ClassId) && x.SubjectId == a.Exam.SubjectId));
            if (ExamWorkflowService.IsSchoolAdmin(currentUser))
                recentAttemptsQuery = recentAttemptsQuery.Where(a => !a.Answers.Any(ans =>
                    ans.Question.QuestionType == itexam_v2.Common.Enums.QuestionType.CloudPractice ||
                    ans.QuestionTypeAtStart == itexam_v2.Common.Enums.QuestionType.CloudPractice));

            if (!currentUser.IsTeacher)
                recentAttemptsQuery = recentAttemptsQuery.Where(a => false);

            var googleLink = await PracticeGradingGrantService.FindTeacherGoogleLinkAsync(_db.UserLogins.AsNoTracking(), currentUser);

            var vm = new TeacherDashboardViewModel
            {
                TeacherName = currentUser.FullName,
                SchoolName = currentUser.SchoolName ?? "Hệ thống ITExam",
                LinkedGoogleEmail = googleLink?.ProviderEmail.Trim(),
                ShowFirstLoginGoogleLinkPrompt = currentUser.IsTeacher && googleLink == null && currentUser.ShouldPromptTeacherGoogleLink,
                TotalLessons = await lessonQuery.CountAsync(),
                TotalPracticeTopics = await topicQuery.CountAsync(),
                TotalQuestionsInBank = await questionQuery.CountAsync(),
                TotalPublishedExams = await examQuery.CountAsync(e => e.IsPublished),
                OpenEditablePracticesCount = await openPracticeQuery.CountAsync()
            };

            vm.RecentStudentAttempts = await recentAttemptsQuery
                .OrderByDescending(a => a.SubmitTime)
                .Take(8)
                .Select(a => new RecentExamAttemptItem
                {
                    AttemptId = a.Id,
                    ExamId = a.ExamId,
                    ExamTitle = a.Exam.Title,
                    StudentName = a.Student.FullName,
                    ClassName = a.ClassId.HasValue
                        ? (a.SchoolClass.SchoolId == teacherSchoolId ? a.SchoolClass.ClassName : null)
                        : (a.Student.SchoolClass.SchoolId == teacherSchoolId ? a.Student.SchoolClass.ClassName : null),
                    TotalScore = a.TotalScore,
                    Status = a.Status,
                    StartTime = a.StartTime,
                    SubmitTime = a.SubmitTime
                })
                .ToListAsync();

            vm.RecentStudentPractices = await recentPracticesQuery
                .OrderByDescending(p => p.CreatedAt)
                .Take(8)
                .Select(p => new RecentPracticeItem
                {
                    PracticeId = p.Id,
                    TopicId = p.TopicId,
                    PracticeTitle = p.PracticeTitle,
                    StudentName = p.Student.FullName,
                    AppType = p.AppType,
                    AccessMode = p.AccessMode,
                    Status = p.Status,
                    CreatedAt = p.CreatedAt,
                    EditExpiresAt = p.EditExpiresAt
                })
                .ToListAsync();

            var classSubjects = await HistoricalExamAssignments(currentUser)
                .Select(a => new { a.ClassId, a.SubjectId }).Distinct().ToListAsync();
            var subjectsByClass = classSubjects.ToLookup(a => a.ClassId, a => a.SubjectId);
            var practiceSubjectsByClass = classSubjects.Where(a => teacherSubjects.Contains(a.SubjectId))
                .ToLookup(a => a.ClassId, a => a.SubjectId);
            var allAssignedClassIds = subjectsByClass.Select(g => g.Key).ToList();
            var classQuery = _db.Classes.AsNoTracking().Where(c => allAssignedClassIds.Contains(c.Id));

            var rawClasses = await classQuery
                .OrderByDescending(c => c.SchoolYear)
                .ThenBy(c => c.Grade)
                .ThenBy(c => c.ClassName)
                .Select(c => new
                {
                    c.Id,
                    c.ClassName,
                    c.Grade,
                    c.SchoolYear,
                    c.IsActive,
                    SchoolName = c.School != null ? c.School.SchoolName : string.Empty,
                    ActiveCount = _db.Users.Count(u => u.ClassId == c.Id && u.Role == UserRole.Student && u.IsActive &&
                        (!adminSchoolId.HasValue || u.SchoolId == adminSchoolId)),
                    HistoryCount = _db.StudentClassHistories
                        .Where(h => h.ClassId == c.Id && (!adminSchoolId.HasValue || h.SchoolId == adminSchoolId))
                        .Select(h => h.StudentId)
                        .Distinct()
                        .Count()
                })
                .ToListAsync();

            vm.Classes = rawClasses
                .Select(c => new DashboardClassOption
                {
                    Id = c.Id,
                    SubjectIds = subjectsByClass[c.Id],
                    PracticeSubjectIds = practiceSubjectsByClass[c.Id],
                    ClassName = c.ClassName,
                    Grade = c.Grade,
                    SchoolYear = c.SchoolYear,
                    IsActive = c.IsActive,
                    SchoolName = c.SchoolName,
                    StudentCount = c.ActiveCount > 0 ? c.ActiveCount : c.HistoryCount
                })
                .ToList();

            var studentAccountClassIds = await new AccessScopeService(_db).GetStudentAccountClassIdsAsync(currentUser);
            if (studentAccountClassIds.Count > 0)
            {
                vm.StudentAccountClasses = await _db.Classes.AsNoTracking()
                    .Where(c => c.IsActive && studentAccountClassIds.Contains(c.Id))
                    .OrderByDescending(c => c.SchoolYear)
                    .ThenBy(c => c.Grade)
                    .ThenBy(c => c.ClassName)
                    .Select(c => new DashboardClassOption
                    {
                        Id = c.Id,
                        ClassName = c.ClassName,
                        Grade = c.Grade,
                        SchoolYear = c.SchoolYear,
                        StudentCount = _db.Users.Count(u => u.ClassId == c.Id && u.Role == UserRole.Student &&
                            u.IsActive && u.SchoolId == currentUser.SchoolId)
                    })
                    .ToListAsync();
            }

            vm.AvailableSchoolYears = vm.Classes.Concat(vm.StudentAccountClasses)
                .Where(c => !string.IsNullOrWhiteSpace(c.SchoolYear))
                .Select(c => c.SchoolYear.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(y => y)
                .ToList();

            var resultSubjects = teacherSubjects.Concat(classSubjects.Select(a => a.SubjectId)).Distinct().ToList();
            vm.Exams = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Where(e => resultSubjects.Contains(e.SubjectId))
                .OrderBy(e => e.Grade)
                .ThenByDescending(e => e.CreatedAt)
                .Select(e => new DashboardExamOption { Id = e.Id, Title = e.Title, Grade = e.Grade, SubjectId = e.SubjectId })
                .ToListAsync();

            vm.PracticeTopics = await topicQuery
                .OrderBy(t => t.Grade)
                .ThenByDescending(t => t.CreatedAt)
                .Select(t => new DashboardPracticeTopicOption { Id = t.Id, Title = t.Title, Grade = t.Grade, SubjectId = t.SubjectId })
                .ToListAsync();

            return model_Result<TeacherDashboardViewModel>.Success(vm);
        }

        public async Task<model_Result<PracticeCollectionResult>> LockOpenPracticesByClassAndTopicAsync(
            int classId,
            int topicId,
            UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<PracticeCollectionResult>.Fail("Bạn không có quyền thu bài và khóa tệp thực hành.");
            }

            if (classId <= 0 || topicId <= 0)
            {
                return model_Result<PracticeCollectionResult>.Fail("Vui lòng chọn đầy đủ Lớp học và Bài thực hành cần khóa.");
            }

            var targetTopic = await AccessScopeService.PracticeTopicsForStaff(_db.PracticeTopics.AsNoTracking(), currentUser,
                    _accessScope.GetTeachingSubjectIds(currentUser))
                .FirstOrDefaultAsync(t => t.Id == topicId);

            if (targetTopic == null)
            {
                return model_Result<PracticeCollectionResult>.Fail("Bạn không có quyền thao tác trên bài thực hành này.");
            }
            if (!await _accessScope.CanAccessClassAsync(currentUser, classId, subjectId: targetTopic.SubjectId))
                return model_Result<PracticeCollectionResult>.Fail("Bạn không được phân công phụ trách lớp học này.");

            var targetClass = await _db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == classId && c.IsActive);
            if (targetClass == null)
                return model_Result<PracticeCollectionResult>.Fail("Bạn không được phân công phụ trách lớp học này.");

            PracticeCollectionResult result;
            using (var transaction = _db.Database.BeginTransaction())
            {
                var submissions = PracticeRosterSubmissions(classId, topicId, currentUser);
                foreach (int id in await submissions.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync())
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(_db, id);

                var practices = await submissions.Include(p => p.Student).OrderBy(p => p.Id).ToListAsync();
                // Bulk split-phase is a separate residual PERF03 item. Until then,
                // never allow the legacy bulk remote path to race an explicit close fence.
                var closurePending = new List<StudentPractice>();
                foreach (var practice in practices)
                    if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id)) closurePending.Add(practice);
                var eligible = practices.Where(p => !closurePending.Any(x => x.Id == p.Id)).ToList();
                var savedDrawingIds = await SavedDrawingIdsAsync(eligible.Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit));
                result = await CollectPracticesAsync(
                    eligible, savedDrawingIds,
                    p => PracticeWorkspaceService.PublishSubmittedFileAsync(_cloudProvider, p),
                    () => _db.SaveChangesAsync(),
                    p => _db.Entry(p).State = EntityState.Detached);
                foreach (var pending in closurePending)
                    result.FailedPractices.Add(new PracticeCollectionFailure { PracticeId = pending.Id, StudentName = pending.Student?.FullName });
                transaction.Commit();
            }

            return model_Result<PracticeCollectionResult>.Success(result,
                $"Lớp {targetClass.ClassName} — {targetTopic.Title}: " +
                $"Đã thu {result.CollectedCount} · Bỏ qua {result.SkippedCount} · Cần thử lại {result.NeedsRetryCount}.");
        }

        internal static async Task<PracticeCollectionResult> CollectPracticesAsync(
            IEnumerable<StudentPractice> practices, HashSet<int> savedDrawingIds,
            Func<StudentPractice, Task> lockFileAsync, Func<Task> saveAsync, Action<StudentPractice> discardChanges)
        {
            var result = new PracticeCollectionResult();
            foreach (var practice in practices)
            {
                bool isDrawing = practice.AppType == WorkspaceAppType.DrawIO;
                bool preparing = practice.IsPreparingFile;
                if (practice.AccessMode != WorkspaceAccessMode.AnyoneCanEdit ||
                    (isDrawing ? !savedDrawingIds.Contains(practice.Id) : !(practice.UsesPrivateStorage || preparing)))
                {
                    result.SkippedCount++;
                    continue;
                }

                bool saving = false;
                try
                {
                    if (isDrawing ? !string.IsNullOrWhiteSpace(practice.DrawingFileId) : !preparing)
                    {
                        await lockFileAsync(practice);
                    }

                    saving = true;
                    practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                    practice.EditExpiresAt = null;
                    if (practice.Status == PracticeStatus.InProgress || !practice.ClosedOrSubmittedAt.HasValue)
                    {
                        practice.ClosedOrSubmittedAt = DateTime.Now;
                    }
                    if (practice.Status == PracticeStatus.InProgress)
                    {
                        practice.Status = PracticeStatus.Submitted;
                    }

                    await saveAsync();
                    result.CollectedCount++;
                }
                catch (Exception ex)
                {
                    var failure = new PracticeCollectionFailure
                    {
                        PracticeId = practice.Id,
                        StudentName = practice.Student?.FullName,
                        SaveFailed = saving
                    };
                    if (saving)
                    {
                        discardChanges(practice);
                    }
                    result.FailedPractices.Add(failure);
                    Trace.TraceWarning("Practice collection failed for {0} ({1}): {2}",
                        practice.Id, saving ? "save" : "lock", ex.GetType().Name);
                }
            }

            return result;
        }

        private IQueryable<StudentPractice> PracticeRosterSubmissions(int classId, int topicId, UserSessionModel currentUser)
        {
            return PracticeRosterSubmissions(GetStaffPractices(currentUser), _db.Users, _db.StudentClassHistories,
                classId, topicId, currentUser.SchoolId, AccessScopeService.IsSystemAdmin(currentUser));
        }

        internal static IQueryable<StudentPractice> PracticeRosterSubmissions(
            IQueryable<StudentPractice> scopedPractices, IQueryable<AppUser> users,
            IQueryable<StudentClassHistory> histories, int classId, int topicId, int? schoolId, bool systemAdmin)
        {
            var studentIds = CurrentClassRosterStudents(users, classId, schoolId, systemAdmin).Select(u => u.Id)
                .Concat(HistoricalClassRosterEntries(histories, classId, schoolId, systemAdmin).Select(h => h.StudentId));
            var candidates = scopedPractices.Where(p => p.TopicId == topicId && studentIds.Contains(p.StudentId) &&
                (p.ClassId == classId || (!p.ClassId.HasValue && p.Student.ClassId == classId)));
            var displayedIds = candidates.GroupBy(p => p.StudentId).Select(group => group.Max(p => p.Id));
            return candidates.Where(p => displayedIds.Contains(p.Id));
        }

        public async Task<model_Result<int>> CountOpenPracticesAsync(int classId, int topicId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsTeacher || classId <= 0 || topicId <= 0)
            {
                return model_Result<int>.Fail("Không có quyền thu bài của lớp này.");
            }

            var topic = await AccessScopeService.PracticeTopicsForStaff(_db.PracticeTopics.AsNoTracking(), currentUser,
                _accessScope.GetTeachingSubjectIds(currentUser)).FirstOrDefaultAsync(t => t.Id == topicId);
            if (topic == null || !await _accessScope.CanAccessClassAsync(currentUser, classId, subjectId: topic.SubjectId))
            {
                return model_Result<int>.Fail("Không thể thu bài của lớp hoặc chủ đề này.");
            }

            return model_Result<int>.Success(await PracticeRosterSubmissions(classId, topicId, currentUser)
                .CountAsync(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit));
        }

        // =====================================================================
        // 3. DASHBOARD QUẢN TRỊ VIÊN (ADMIN)
        // =====================================================================
        public async Task<model_Result<AdminDashboardViewModel>> GetAdminDashboardAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<AdminDashboardViewModel>.Fail("Chức năng chỉ dành cho Quản trị viên.");
            }

            if (currentUser.SchoolId.HasValue)
            {
                int schoolId = currentUser.SchoolId.Value;
                var users = AccessScopeService.UsersInSchool(_db.Users.AsNoTracking(), schoolId);
                var schoolDashboard = new AdminDashboardViewModel
                {
                    SchoolName = currentUser.SchoolName ?? "Trường của bạn",
                    TotalClasses = await AccessScopeService.ClassesInSchool(_db.Classes.AsNoTracking(), schoolId).CountAsync(),
                    TotalTeachers = await users.CountAsync(u => u.Role == UserRole.Teacher),
                    TotalStudents = await users.CountAsync(u => u.Role == UserRole.Student),
                    TotalQuestions = await _db.Questions.CountAsync(q => q.IsActive && q.SchoolId == schoolId),
                    TotalExams = await _db.Exams.CountAsync(e => e.SchoolId == schoolId),
                    TotalLessons = await _db.Lessons.AsNoTracking().CountAsync(l => l.SchoolId == schoolId),
                    TotalExamSubmissions = await SchoolExamSubmissions(_db.ExamAttempts.AsNoTracking(), schoolId).CountAsync(),
                    TotalPracticeSubmissions = await SchoolPracticeSubmissions(_db.StudentPractices.AsNoTracking(), schoolId).CountAsync()
                };

                return model_Result<AdminDashboardViewModel>.Success(schoolDashboard);
            }

            var vm = new AdminDashboardViewModel
            {
                TotalSchools = await _db.Schools.AsNoTracking().CountAsync(),
                TotalClasses = await _db.Classes.AsNoTracking().CountAsync(),
                TotalTeachers = await _db.Users.AsNoTracking().CountAsync(u => u.Role == UserRole.Teacher),
                TotalStudents = await _db.Users.AsNoTracking().CountAsync(u => u.Role == UserRole.Student),
                TotalQuestions = await _db.Questions.AsNoTracking().CountAsync(q => q.IsActive),
                TotalExams = await _db.Exams.AsNoTracking().CountAsync()
            };

            return model_Result<AdminDashboardViewModel>.Success(vm);
        }

        internal static IQueryable<ExamAttempt> SchoolExamSubmissions(IQueryable<ExamAttempt> attempts, int schoolId)
        {
            return ExamWorkflowService.OfficialSubmissions(AccessScopeService.ExamAttemptsInSchool(attempts, schoolId));
        }

        internal static IQueryable<StudentPractice> SchoolPracticeSubmissions(IQueryable<StudentPractice> practices, int schoolId)
        {
            return AccessScopeService.StudentPracticesInSchool(practices, schoolId)
                .Where(p => p.Status == PracticeStatus.Submitted || p.Status == PracticeStatus.Reviewed || p.Status == PracticeStatus.Graded);
        }

        private IQueryable<StudentPractice> GetStaffPractices(UserSessionModel currentUser)
        {
            return AccessScopeService.StudentPracticesForStaff(_db.StudentPractices, currentUser,
                _accessScope.GetTeachingSubjectIds(currentUser));
        }

        private IQueryable<TeacherClassAssignment> TeacherAssignments(UserSessionModel teacher, bool includeArchivedClasses)
        {
            return AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(), teacher,
                _accessScope.GetEffectiveTeacherSubjectId(teacher), includeArchivedClasses);
        }

        private IQueryable<TeacherClassAssignment> HistoricalExamAssignments(UserSessionModel teacher)
        {
            return AccessScopeService.HistoricalTeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(), teacher);
        }

        private static IQueryable<StudentPractice> PracticesInAssignedClasses(IQueryable<StudentPractice> practices,
            IQueryable<TeacherClassAssignment> assignments)
        {
            return practices.Where(p => assignments.Any(a => a.ClassId == (p.ClassId ?? p.Student.ClassId) &&
                a.SubjectId == p.Topic.SubjectId));
        }

        /// <summary>
        /// Bài draw.io chỉ được thu khi đã có ảnh sơ đồ; bài chưa lưu lần nào vẫn để học sinh vẽ tiếp và lưu.
        /// </summary>
        private async Task<HashSet<int>> SavedDrawingIdsAsync(IEnumerable<StudentPractice> practices)
        {
            var drawingIds = practices.Where(p => p.AppType == WorkspaceAppType.DrawIO).Select(p => p.Id).ToList();
            if (drawingIds.Count == 0)
            {
                return new HashSet<int>();
            }

            var saved = new HashSet<int>(await _db.StudentPracticeImages
                .Where(i => drawingIds.Contains(i.PracticeId))
                .Select(i => i.PracticeId)
                .ToListAsync());
            saved.UnionWith(practices.Where(p => p.AppType == WorkspaceAppType.DrawIO && !string.IsNullOrWhiteSpace(p.DrawingFileId))
                .Select(p => p.Id));
            return saved;
        }

        // =====================================================================
        // 4. THU HỒI QUYỀN SỬA CÁC BÀI THỰC HÀNH QUÁ HẠN HOẶC CUỐI TIẾT HỌC
        // =====================================================================
        public async Task<model_Result<int>> LockExpiredPracticesAsync()
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Chỉ Giáo viên hoặc Quản trị viên mới được phép khóa tệp thực hành.");
            }

            var assignments = TeacherAssignments(currentUser, includeArchivedClasses: false);
            var query = PracticesInAssignedClasses(GetStaffPractices(currentUser), assignments)
                .Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit);

            int lockedCount = 0;
            using (var transaction = _db.Database.BeginTransaction())
            {
                foreach (int id in await query.OrderBy(p => p.Id).Select(p => p.Id).ToListAsync())
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(_db, id);

                var openPractices = await query.ToListAsync();
                var savedDrawingIds = await SavedDrawingIdsAsync(openPractices);
                foreach (var item in openPractices.Where(p => p.UsesPrivateStorage || p.IsPreparingFile || savedDrawingIds.Contains(p.Id)))
                {
                    try
                    {
                        if (await PracticeClosureIntent.HasActiveAsync(_db, item.Id)) continue;
                        await PracticeWorkspaceService.PublishSubmittedFileAsync(_cloudProvider, item);

                        item.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                        item.EditExpiresAt = null;
                        item.ClosedOrSubmittedAt = DateTime.Now;
                        if (item.Status == PracticeStatus.InProgress)
                        {
                            item.Status = PracticeStatus.Submitted;
                        }
                        lockedCount++;
                    }
                    catch
                    {
                        // Bỏ qua tệp lỗi kết nối đơn lẻ để tiếp tục khóa các tệp còn lại
                    }
                }

                if (lockedCount > 0)
                {
                    await _db.SaveChangesAsync();
                }

                transaction.Commit();
            }

            return model_Result<int>.Success(lockedCount, $"Đã thu hồi quyền sửa và chuyển sang View-Only cho {lockedCount} bài thực hành.");
        }

        // =====================================================================
        // 5. LẤY DANH SÁCH TOÀN BỘ HỌC SINH CỦA LỚP THEO ĐỀ KIỂM TRA CỤ THỂ
        // =====================================================================
        public async Task<model_Result<List<ClassExamStudentStatusItem>>> GetClassExamRosterStatusAsync(
            int classId,
            int examId,
            UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<List<ClassExamStudentStatusItem>>.Fail("Bạn không có quyền xem bảng điểm lớp học.");
            }

            if (classId <= 0 || examId <= 0)
            {
                return model_Result<List<ClassExamStudentStatusItem>>.Fail("Vui lòng chọn đầy đủ Lớp học và Đề kiểm tra.");
            }

            var examScope = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Where(e => e.Id == examId)
                .Select(e => new { e.SubjectId })
                .FirstOrDefaultAsync();

            if (examScope == null)
            {
                return model_Result<List<ClassExamStudentStatusItem>>.Fail("Bạn không có quyền xem kết quả của đề kiểm tra này.");
            }
            if (!await HistoricalExamAssignments(currentUser).AnyAsync(a => a.ClassId == classId && a.SubjectId == examScope.SubjectId))
                return model_Result<List<ClassExamStudentStatusItem>>.Fail("Bạn không được phân công phụ trách lớp học này.");
            bool canManageAttempts = await _accessScope.CanAccessClassAsync(currentUser, classId,
                includeArchivedClasses: true, subjectId: examScope.SubjectId);

            var targetClass = await _db.Classes
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == classId);

            if (targetClass == null)
            {
                return model_Result<List<ClassExamStudentStatusItem>>.Fail("Không tìm thấy lớp học được chọn.");
            }

            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            int? schoolId = currentUser.SchoolId;
            var studentsInClass = await GetClassRosterStudentsAsync(classId, schoolId, systemAdmin);

            if (studentsInClass.Count == 0)
            {
                return model_Result<List<ClassExamStudentStatusItem>>.Success(new List<ClassExamStudentStatusItem>());
            }

            var studentIds = studentsInClass.Select(s => s.Id).ToList();
            bool hidePracticeScores = ExamWorkflowService.IsSchoolAdmin(currentUser) &&
                await _db.ExamAttemptAnswers.AnyAsync(ans => ans.Attempt.ExamId == examId &&
                    (ans.Question.QuestionType == itexam_v2.Common.Enums.QuestionType.CloudPractice ||
                     ans.QuestionTypeAtStart == itexam_v2.Common.Enums.QuestionType.CloudPractice));

            var practiceAnswers = ExamPracticeRules.PracticeAnswers(_db.ExamAttemptAnswers);
            var rosterAttempts = _db.ExamAttempts
                .AsNoTracking()
                .Where(a => a.ExamId == examId &&
                            studentIds.Contains(a.StudentId) &&
                            (a.ClassId == classId || !a.ClassId.HasValue));
            var focusReviewableAttempts = rosterAttempts;
            if (!canManageAttempts && currentUser.IsTeacher)
            {
                var assignments = HistoricalExamAssignments(currentUser);
                focusReviewableAttempts = ExamWorkflowService.FinalizedResultAttempts(
                    ExamWorkflowService.TeacherReviewableAttempts(rosterAttempts, _db.StudentClassHistories,
                        currentUser.SchoolId.Value, assignments));
                rosterAttempts = ReadOnlyExamRosterAttempts(rosterAttempts, _db.StudentClassHistories,
                    currentUser.SchoolId.Value, assignments);
            }

            var attempts = await (from a in rosterAttempts
                let focusVisible = a.FocusMonitoringEnabled && !hidePracticeScores && focusReviewableAttempts.Any(f => f.Id == a.Id)
                select new ClassExamAttempt
                {
                    Id = a.Id,
                    StudentId = a.StudentId,
                    AttemptNumber = a.AttemptNumber,
                    TotalScore = a.TotalScore,
                    Status = a.Status,
                    SubmitTime = a.SubmitTime,
                    VoidedAtUtc = a.VoidedAtUtc,
                    FocusMonitoringEnabled = focusVisible,
                    TabSwitchCount = focusVisible ? a.FocusEvents.Count(e => e.EventType == ExamFocusEvent.TabHidden) : 0,
                    DevToolsCount = focusVisible ? a.FocusEvents.Count(e => e.EventType == ExamFocusEvent.DevToolsDetected) : 0,
                    TotalAwaySeconds = focusVisible ? a.FocusEvents.Where(e => e.EventType == ExamFocusEvent.TabHidden)
                        .Sum(e => (long?)e.DurationSeconds) ?? 0L : 0L,
                    HasPracticeQuestions = practiceAnswers.Any(ans => ans.AttemptId == a.Id),
                    PendingPracticeCount = practiceAnswers.Count(ans => ans.AttemptId == a.Id && ans.RequiresManualGrading && !ans.ManualGradedAt.HasValue)
                })
                .ToListAsync();

            var attemptsByStudent = attempts
                .GroupBy(a => a.StudentId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var rosterResult = new List<ClassExamStudentStatusItem>();

            foreach (var st in studentsInClass)
            {
                attemptsByStudent.TryGetValue(st.Id, out var studentAttempts);
                var row = BuildExamRosterResult(studentAttempts ?? Enumerable.Empty<ClassExamAttempt>(), canManageAttempts,
                    hidePracticeScores, canViewVoidedAttempts: currentUser.IsTeacher);
                row.StudentId = st.Id;
                row.StudentName = st.FullName;
                row.Username = st.Username;
                row.ClassName = targetClass.ClassName;
                rosterResult.Add(row);
            }

            await AttachPdfLinksAsync(rosterResult, currentUser, allowOriginalDrive: canManageAttempts);
            return model_Result<List<ClassExamStudentStatusItem>>.Success(rosterResult);
        }

        internal static IQueryable<ExamAttempt> ReadOnlyExamRosterAttempts(IQueryable<ExamAttempt> rosterAttempts,
            IQueryable<StudentClassHistory> histories, int schoolId, IQueryable<TeacherClassAssignment> assignments)
        {
            var reviewable = ExamWorkflowService.FinalizedResultAttempts(
                ExamWorkflowService.TeacherReviewableAttempts(rosterAttempts, histories, schoolId, assignments));
            return rosterAttempts.Where(a => !a.VoidedAtUtc.HasValue || reviewable.Any(r => r.Id == a.Id));
        }

        internal sealed class ClassExamAttempt
        {
            public int Id { get; set; }
            public int StudentId { get; set; }
            public int AttemptNumber { get; set; }
            public decimal TotalScore { get; set; }
            public ExamAttemptStatus Status { get; set; }
            public DateTime? SubmitTime { get; set; }
            public DateTime? VoidedAtUtc { get; set; }
            public bool FocusMonitoringEnabled { get; set; }
            public int TabSwitchCount { get; set; }
            public int DevToolsCount { get; set; }
            public long TotalAwaySeconds { get; set; }
            public bool HasPracticeQuestions { get; set; }
            public int PendingPracticeCount { get; set; }
        }

        internal static ClassExamStudentStatusItem BuildExamRosterResult(IEnumerable<ClassExamAttempt> attempts,
            bool canManageAttempts, bool hidePracticeScores, bool canViewVoidedAttempts = false)
        {
            var latestCompleted = attempts.Where(a => !a.VoidedAtUtc.HasValue && ExamWorkflowService.CanReviewAttempt(a.Status))
                .OrderByDescending(a => a.SubmitTime).ThenByDescending(a => a.Id).FirstOrDefault();
            var doingAttempt = attempts.Where(a => a.Status == ExamAttemptStatus.Doing)
                .OrderByDescending(a => a.Id).FirstOrDefault();
            bool hasDoingAttempt = doingAttempt != null;
            var displayedAttempt = latestCompleted ?? doingAttempt;
            var row = new ClassExamStudentStatusItem
            {
                StatusCode = latestCompleted != null ? "Completed" : hasDoingAttempt ? "Doing" : "NotStarted",
                AttemptId = hidePracticeScores ? null : latestCompleted?.Id,
                AttemptNumber = latestCompleted?.AttemptNumber,
                TotalScore = hidePracticeScores ? null : latestCompleted?.TotalScore,
                HasPracticeQuestions = canManageAttempts && latestCompleted?.HasPracticeQuestions == true,
                PendingPracticeCount = canManageAttempts && latestCompleted != null ? latestCompleted.PendingPracticeCount : 0,
                HasPendingPracticeGrade = canManageAttempts && latestCompleted != null && latestCompleted.PendingPracticeCount > 0,
                CanVoidAttempt = canManageAttempts && latestCompleted != null,
                IsCurrentlyRetaking = latestCompleted != null && hasDoingAttempt,
                FocusMonitoringEnabled = displayedAttempt?.FocusMonitoringEnabled == true,
                TabSwitchCount = displayedAttempt?.TabSwitchCount ?? 0,
                DevToolsCount = displayedAttempt?.DevToolsCount ?? 0,
                TotalAwaySeconds = displayedAttempt?.TotalAwaySeconds ?? 0,
                SubmitTimeText = latestCompleted != null ? latestCompleted.SubmitTime?.ToString("dd/MM/yyyy HH:mm") ?? "-"
                    : hasDoingAttempt ? "Đang trong giờ làm bài" : "-"
            };
            if (canManageAttempts || canViewVoidedAttempts)
            {
                row.VoidedAttemptIds = attempts.Where(a => a.VoidedAtUtc.HasValue)
                    .OrderByDescending(a => a.VoidedAtUtc).ThenByDescending(a => a.Id).Select(a => a.Id).ToList();
            }
            return row;
        }

        private async Task AttachPdfLinksAsync(List<ClassExamStudentStatusItem> roster, UserSessionModel currentUser,
            bool allowOriginalDrive)
        {
            var attemptIds = roster.Where(r => r.AttemptId.HasValue).Select(r => r.AttemptId.Value).ToList();
            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            if (attemptIds.Count == 0 || (!systemAdmin && !currentUser.SchoolId.HasValue))
                return;

            // Cùng phạm vi trường với Exam/PracticeArtifact: học sinh đã chuyển trường thì không hiện liên kết PDF.
            var attempts = _db.ExamAttempts.AsNoTracking().Where(a => attemptIds.Contains(a.Id) && a.Student.Role == UserRole.Student);
            if (!systemAdmin)
                attempts = AccessScopeService.ExamAttemptsInSchool(attempts, currentUser.SchoolId.Value);
            var reviewableAttemptIds = attempts.Select(a => a.Id);

            var pdfArtifacts = await _db.ExamPracticeArtifacts.AsNoTracking()
                .Where(f => reviewableAttemptIds.Contains(f.AttemptId) && f.AppType != WorkspaceAppType.DrawIO &&
                    f.SchoolId == f.Attempt.Exam.SchoolId && f.StudentId == f.Attempt.StudentId)
                .Select(f => new
                {
                    f.AttemptId,
                    f.QuestionId,
                    HasPdfSnapshot = f.Content != null && f.CapturedAt != null && f.CaptureError == null,
                    HasOriginalDrive = f.CloudFileId != null && f.PermissionId != null &&
                        f.PermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix) &&
                        f.DriveVerifiedAtUtc != null && f.CaptureError == null
                })
                .ToListAsync();
            if (pdfArtifacts.Count == 0)
                return;

            var pdfAttemptIds = pdfArtifacts.Select(f => f.AttemptId).Distinct().ToList();
            var answers = await _db.ExamAttemptAnswers.AsNoTracking()
                .Where(a => pdfAttemptIds.Contains(a.AttemptId))
                .Select(a => new { a.AttemptId, a.Id, a.QuestionId })
                .ToListAsync();

            var links = ExamPdfLinks.Build(
                answers.Select(a => (a.AttemptId, a.Id, a.QuestionId)),
                pdfArtifacts.Select(f => (f.AttemptId, f.QuestionId, f.HasOriginalDrive || f.HasPdfSnapshot, f.HasOriginalDrive, f.HasPdfSnapshot)),
                allowOriginalDrive);
            foreach (var item in roster)
            {
                if (item.AttemptId.HasValue && links.TryGetValue(item.AttemptId.Value, out var attemptLinks))
                    item.PdfLinks = attemptLinks;
            }
        }

        public async Task<model_Result<ExamResultsExportFile>> ExportExamResultsAsync(int examId, UserSessionModel currentUser, string schoolYear = null)
        {
            if (currentUser == null || !currentUser.IsTeacher)
            {
                return model_Result<ExamResultsExportFile>.Fail("Chỉ giáo viên phụ trách mới xuất được kết quả kiểm tra.");
            }

            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Where(e => e.Id == examId)
                .Select(e => new { e.Title, e.Grade, e.SchoolId, e.SubjectId })
                .FirstOrDefaultAsync();
            if (exam == null)
            {
                return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền xuất kết quả của đề kiểm tra này.");
            }

            bool filterByYear = !string.IsNullOrWhiteSpace(schoolYear);
            var classIds = await HistoricalExamAssignments(currentUser).Where(a => a.SubjectId == exam.SubjectId)
                .Select(a => a.ClassId).Distinct().ToListAsync();
            if (classIds.Count == 0 && !_accessScope.CanAccessTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
                return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền xuất kết quả của đề kiểm tra này.");
            var classesQuery = _db.Classes.AsNoTracking()
                .Where(c => classIds.Contains(c.Id) && c.Grade == exam.Grade);
            if (filterByYear)
            {
                string sy = schoolYear.Trim();
                classesQuery = classesQuery.Where(c => c.SchoolYear == sy);
            }

            var classes = await classesQuery
                .OrderBy(c => c.ClassName)
                .Select(c => new { c.Id, c.ClassName })
                .ToListAsync();

            var sheets = new List<ExamResultExportSheet>();
            foreach (var cls in classes)
            {
                var roster = await GetClassExamRosterStatusAsync(cls.Id, examId, currentUser);
                if (!roster.IsSuccess || roster.Data == null) continue;

                var attemptIds = roster.Data.Where(i => i.AttemptId.HasValue).Select(i => i.AttemptId.Value).ToList();
                var answers = attemptIds.Count == 0
                    ? new Dictionary<int, List<ExamAnswerScore>>()
                    : (await _db.ExamAttemptAnswers.AsNoTracking()
                        .Where(a => attemptIds.Contains(a.AttemptId))
                        .Select(a => new { a.AttemptId, a.EarnedScore, a.RequiresManualGrading, a.ManualGradedAt, a.TeacherFeedback })
                        .ToListAsync())
                        .GroupBy(a => a.AttemptId)
                        .ToDictionary(g => g.Key, g => g.Select(a => new ExamAnswerScore
                        {
                            EarnedScore = a.EarnedScore,
                            RequiresManualGrading = a.RequiresManualGrading,
                            IsGraded = a.ManualGradedAt.HasValue,
                            TeacherFeedback = a.TeacherFeedback
                        }).ToList());

                sheets.Add(new ExamResultExportSheet
                {
                    ClassName = cls.ClassName,
                    Rows = roster.Data.Select(i => ExamResultsWorkbook.ToRow(i,
                        i.AttemptId.HasValue && answers.TryGetValue(i.AttemptId.Value, out var list) ? list : null)).ToList()
                });
            }

            return model_Result<ExamResultsExportFile>.Success(new ExamResultsExportFile
            {
                Content = ExamResultsWorkbook.Build(exam.Title, sheets),
                FileName = ExamResultsWorkbook.FileName(exam.Title, DateTime.Now)
            });
        }

        // =====================================================================
        // 6. LẤY DANH SÁCH TOÀN BỘ HỌC SINH CỦA LỚP THEO CHỦ ĐỀ THỰC HÀNH CỤ THỂ
        // =====================================================================
        public async Task<model_Result<List<TeacherPracticeFilterItem>>> FilterStudentPracticesAsync(
            int? classId,
            int? topicId,
            UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
            {
                return model_Result<List<TeacherPracticeFilterItem>>.Fail("Bạn không có quyền truy cập danh sách bài thực hành.");
            }

            if (!classId.HasValue || classId.Value <= 0 || !topicId.HasValue || topicId.Value <= 0)
            {
                return model_Result<List<TeacherPracticeFilterItem>>.Fail("Vui lòng chọn đầy đủ Lớp học và Bài thực hành.");
            }

            int targetClassId = classId.Value;
            int targetTopicId = topicId.Value;

            var targetTopic = await AccessScopeService.PracticeTopicsForStaff(_db.PracticeTopics.AsNoTracking(), currentUser,
                    _accessScope.GetTeachingSubjectIds(currentUser))
                .FirstOrDefaultAsync(t => t.Id == targetTopicId);

            if (targetTopic == null)
            {
                return model_Result<List<TeacherPracticeFilterItem>>.Fail("Bạn không có quyền thao tác trên bài thực hành này.");
            }
            if (!await _accessScope.CanAccessClassAsync(currentUser, targetClassId, includeArchivedClasses: true, subjectId: targetTopic.SubjectId))
                return model_Result<List<TeacherPracticeFilterItem>>.Fail("Bạn không được phân công phụ trách lớp học này.");

            var targetClass = await _db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == targetClassId);
            if (targetClass == null)
                return model_Result<List<TeacherPracticeFilterItem>>.Fail("Bạn không được phân công phụ trách lớp học này.");

            int? schoolId = currentUser.SchoolId;
            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            var studentsInClass = await GetClassRosterStudentsAsync(targetClassId, schoolId, systemAdmin);

            if (studentsInClass.Count == 0)
            {
                return model_Result<List<TeacherPracticeFilterItem>>.Success(new List<TeacherPracticeFilterItem>());
            }

            var practices = await PracticeRosterSubmissions(targetClassId, targetTopicId, currentUser)
                .AsNoTracking()
                .Select(p => new
                {
                    p.Id,
                    p.StudentId,
                    p.PracticeTitle,
                    p.AppType,
                    p.AccessMode,
                    p.Status,
                    p.Score,
                    p.TeacherFeedback,
                    p.CreatedAt,
                    p.ClosedOrSubmittedAt
                })
                .ToListAsync();

            var practiceByStudent = practices.ToDictionary(p => p.StudentId);

            var rosterResult = new List<TeacherPracticeFilterItem>();

            foreach (var st in studentsInClass)
            {
                if (!practiceByStudent.TryGetValue(st.Id, out var pr))
                {
                    rosterResult.Add(new TeacherPracticeFilterItem
                    {
                        StudentId = st.Id,
                        StudentName = st.FullName,
                        Username = st.Username,
                        ClassName = targetClass.ClassName,
                        PracticeId = null,
                        TopicId = targetTopicId,
                        PracticeTitle = targetTopic.Title,
                        StatusCode = "NotStarted",
                        AppType = targetTopic.AppType,
                        AccessMode = WorkspaceAccessMode.AnyoneViewOnly,
                        Status = null,
                        Score = null,
                        TeacherFeedback = null,
                        StartedTimeText = null,
                        ClosedTimeText = null
                    });
                    continue;
                }

                rosterResult.Add(new TeacherPracticeFilterItem
                {
                    StudentId = st.Id,
                    StudentName = st.FullName,
                    Username = st.Username,
                    ClassName = targetClass.ClassName,
                    PracticeId = pr.Id,
                    TopicId = targetTopicId,
                    PracticeTitle = pr.PracticeTitle,
                    StatusCode = PracticeRosterStatus(pr.Status, pr.AccessMode),
                    AppType = pr.AppType,
                    AccessMode = pr.AccessMode,
                    Status = pr.Status,
                    Score = pr.Score,
                    TeacherFeedback = pr.TeacherFeedback,
                    StartedTimeText = pr.CreatedAt.ToString("dd/MM/yyyy HH:mm"),
                    ClosedTimeText = pr.ClosedOrSubmittedAt?.ToString("dd/MM/yyyy HH:mm")
                });
            }

            return model_Result<List<TeacherPracticeFilterItem>>.Success(rosterResult);
        }

        internal static string PracticeRosterStatus(PracticeStatus status, WorkspaceAccessMode accessMode)
        {
            if (status == PracticeStatus.Graded) return "Graded";
            if (status == PracticeStatus.Submitted) return "Submitted";
            if (status == PracticeStatus.Reviewed) return "Reviewed";
            return accessMode == WorkspaceAccessMode.AnyoneCanEdit ? "Open" : "Locked";
        }

        private class RosterStudentRow
        {
            public int Id { get; set; }
            public string FullName { get; set; }
            public string Username { get; set; }
        }

        /// <summary>
        /// Lấy danh sách học sinh của một lớp phục vụ báo cáo:
        /// kết hợp học sinh đang học hiện tại và học sinh từng thuộc lớp này trong StudentClassHistories
        /// (kể cả học sinh đã lên lớp hoặc khối 9 đã tốt nghiệp bị khóa tài khoản).
        /// </summary>
        private async Task<List<RosterStudentRow>> GetClassRosterStudentsAsync(int classId, int? schoolId, bool systemAdmin)
        {
            var currentStudents = await CurrentClassRosterStudents(_db.Users.AsNoTracking(), classId, schoolId, systemAdmin)
                .Select(u => new RosterStudentRow
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Username = u.Username
                })
                .ToListAsync();

            var historicalStudents = await HistoricalClassRosterEntries(_db.StudentClassHistories.AsNoTracking(), classId, schoolId, systemAdmin)
                .Select(h => new RosterStudentRow
                {
                    Id = h.StudentId,
                    FullName = h.Student.FullName,
                    Username = h.Student.Username
                })
                .ToListAsync();

            var merged = new Dictionary<int, RosterStudentRow>();
            foreach (var s in currentStudents) merged[s.Id] = s;
            foreach (var s in historicalStudents)
            {
                if (!merged.ContainsKey(s.Id)) merged[s.Id] = s;
            }

            return merged.Values
                .OrderBy(s => s.FullName)
                .ThenBy(s => s.Username)
                .ToList();
        }

        private static IQueryable<AppUser> CurrentClassRosterStudents(
            IQueryable<AppUser> users, int classId, int? schoolId, bool systemAdmin)
        {
            return users.Where(u => u.Role == UserRole.Student && u.ClassId == classId && u.IsActive &&
                (systemAdmin || !schoolId.HasValue || u.SchoolId == schoolId));
        }

        private static IQueryable<StudentClassHistory> HistoricalClassRosterEntries(
            IQueryable<StudentClassHistory> histories, int classId, int? schoolId, bool systemAdmin)
        {
            return histories.Where(h => h.ClassId == classId &&
                (systemAdmin || !schoolId.HasValue || h.SchoolId == schoolId));
        }
    }
}