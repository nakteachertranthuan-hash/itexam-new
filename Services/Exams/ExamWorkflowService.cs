using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;

namespace itexam_v2.Services.Exams
{
    public interface IExamWorkflowService
    {
        Task<model_Result<List<ExamCatalogItemViewModel>>> GetAvailableExamsForStudentAsync(UserSessionModel currentUser);
        Task<model_Result<ExamPaperViewModel>> StartOrResumeAttemptAsync(int examId, string accessCode = null, bool resumeOnly = false);
        Task<model_Result<int>> GetRemainingTimeAsync(int attemptId, UserSessionModel student);
        Task<model_Result<string>> SaveSingleAnswerAsync(SaveAnswerInputModel input);
        Task<model_Result<bool>> ToggleFlagQuestionAsync(ToggleFlagQuestionInputModel input);
        Task<model_Result<ExamPaperViewModel>> BuildExamPreviewForTeacherAsync(int examId, UserSessionModel currentUser);
        Task<model_Result<TeacherPreviewGradeResultViewModel>> GradeExamPreviewAsync(TeacherPreviewGradeInputModel input, UserSessionModel currentUser);
        Task<model_Result<ExamSubmissionReceipt>> SubmitAndGradeExamAsync(SubmitExamInputModel input);
        Task<model_Result<ExamAttemptResultViewModel>> GetAttemptResultAsync(int attemptId, UserSessionModel currentUser,
            bool includeFocusEvents = true);
        Task<model_Result<PracticalGradingQueueViewModel>> GetPracticalGradingQueueAsync(UserSessionModel currentUser,
            int? gradeLevel, int? examId, int? classId);
        Task<model_Result<ExamPracticeArtifactFile>> GetPracticeArtifactAsync(int attemptId, int questionId, UserSessionModel currentUser);
        Task<model_Result<decimal>> GradePracticeAnswerAsync(PracticeGradeInputModel input, UserSessionModel currentUser);
        Task<model_Result<bool>> RecheckPracticeAsync(int attemptId, int questionId, UserSessionModel currentUser);
        Task<model_Result<decimal>> GradeAttemptAsync(ExamAttemptGradeInputModel input, UserSessionModel currentUser);
        Task<model_Result<int>> VoidAttemptAsync(VoidExamAttemptInputModel input, UserSessionModel currentUser);
        Task<model_Result<List<ExamPracticeGradeQuestionViewModel>>> GetAttemptPracticeGradeDetailsAsync(int? attemptId, UserSessionModel currentUser);
        Task<int> FinalizeExpiredAttemptsAsync(UserSessionModel currentUser);
        Task<int> FinalizeExpiredAttemptsForExamAsync(int examId, UserSessionModel currentUser);
    }

    public class ExamWorkflowService : IExamWorkflowService
    {
        private const int NetworkGracePeriodSeconds = ExamExpiryPolicy.NetworkGracePeriodSeconds;
        private const string ExamSchoolUnavailable = "Đề kiểm tra chưa được gán trường. Không thể bắt đầu hoặc tiếp tục lượt làm bài.";

        private readonly ItExamDbContext _db;
        private readonly IClock _clock;
        private readonly ExamAnswerService _answerService;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IQuestionStrategyFactory _questionStrategyFactory;
        private readonly IAccessScopeService _accessScope;
        private readonly IExamPracticeService _practiceService;

        [ThreadStatic]
        private static Random _localRandom;
        private static Random RandomInstance => _localRandom ?? (_localRandom = new Random(Guid.NewGuid().GetHashCode()));

        public ExamWorkflowService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IQuestionStrategyFactory questionStrategyFactory,
            IAccessScopeService accessScope = null,
            IExamPracticeService practiceService = null,
            IClock clock = null)
        {
            _practiceService = practiceService;
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _clock = clock ?? SystemClock.Instance;
            _answerService = new ExamAnswerService(_db, _clock);
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _questionStrategyFactory = questionStrategyFactory ?? throw new ArgumentNullException(nameof(questionStrategyFactory));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        public async Task<model_Result<List<ExamCatalogItemViewModel>>> GetAvailableExamsForStudentAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsStudent || !currentUser.Grade.HasValue)
            {
                return model_Result<List<ExamCatalogItemViewModel>>.Fail("Tài khoản học sinh chưa có thông tin Khối lớp hợp lệ.");
            }

            int studentId = currentUser.UserId;
            var now = _clock.LegacyLocalNow();

            var rawExams = await VisibleStudentExams(_db.Exams.AsNoTracking(), currentUser)
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new
                {
                    RequiresAccessCode = (e.AccessCode != null && e.AccessCode.Trim() != ""),
                    ExamId = e.Id,
                    Title = e.Title,
                    Description = e.Description,
                    Grade = e.Grade,
                    DurationMinutes = e.DurationMinutes,
                    MaxAttempts = e.MaxAttempts,
                    TotalQuestions = e.ExamQuestions.Count(),
                    e.QuestionMatrixJson,
                    ActiveTypes = e.ExamQuestions.Where(eq => e.QuestionMatrixJson != null && eq.Question.IsActive)
                        .Select(eq => eq.Question.QuestionType),
                    UsedAttempts = e.ExamAttempts.Count(a => a.StudentId == studentId && !a.VoidedAtUtc.HasValue && a.Status != ExamAttemptStatus.Doing),
                    e.AllowStudentViewResult,
                    HighestScore = e.ExamAttempts
                        .Where(a => e.AllowStudentViewResult && a.StudentId == studentId && !a.VoidedAtUtc.HasValue && a.Status != ExamAttemptStatus.Doing)
                        .Max(a => (decimal?)a.TotalScore),
                    LatestResultAttemptId = e.ExamAttempts
                        .Where(a => a.StudentId == studentId && !a.VoidedAtUtc.HasValue &&
                            (a.Status == ExamAttemptStatus.Submitted || a.Status == ExamAttemptStatus.TimeoutSubmitted))
                        .OrderByDescending(a => a.SubmitTime).ThenByDescending(a => a.Id)
                        .Select(a => (int?)a.Id).FirstOrDefault(),
                    HasActiveAttempt = e.ExamAttempts.Any(a => a.StudentId == studentId && a.Status == ExamAttemptStatus.Doing && a.ExpiresAt > now),
                    HasExpiredAttempt = e.ExamAttempts.Any(a => a.StudentId == studentId && a.Status == ExamAttemptStatus.Doing && a.ExpiresAt <= now)
                })
                .ToListAsync();

            var exams = rawExams.Select(e => new ExamCatalogItemViewModel
            {
                RequiresAccessCode = e.RequiresAccessCode,
                ExamId = e.ExamId,
                Title = e.Title,
                Description = e.Description,
                Grade = e.Grade,
                DurationMinutes = e.DurationMinutes,
                MaxAttempts = e.MaxAttempts,
                TotalQuestions = ExamQuestionMatrix.GetEffectiveCount(e.QuestionMatrixJson, e.TotalQuestions, e.ActiveTypes),
                UsedAttempts = e.UsedAttempts,
                HighestScore = e.HighestScore,
                AllowStudentViewResult = e.AllowStudentViewResult,
                LatestResultAttemptId = e.LatestResultAttemptId,
                HasActiveAttempt = e.HasActiveAttempt,
                HasExpiredAttempt = e.HasExpiredAttempt
            }).ToList();

            return model_Result<List<ExamCatalogItemViewModel>>.Success(exams);
        }

        internal static IQueryable<Exam> VisibleStudentExams(IQueryable<Exam> exams, UserSessionModel student)
        {
            return AccessScopeService.ExamsInScope(exams, student)
                .Where(e => e.Grade == student.Grade && e.IsPublished);
        }

        internal static IQueryable<int> CompletedVisibleExamIds(
            IQueryable<ExamAttempt> attempts, IQueryable<Exam> visibleExams, int studentId)
        {
            return CountedAttempts(attempts)
                .Where(a => a.StudentId == studentId && visibleExams.Any(e => e.Id == a.ExamId))
                .Select(a => a.ExamId)
                .Distinct();
        }

        public Task<model_Result<ExamPaperViewModel>> StartOrResumeAttemptAsync(int examId, string accessCode = null, bool resumeOnly = false) =>
            LoadAttemptAsync(examId, accessCode, resumeOnly, readOnly: false);

        public Task<model_Result<ExamPaperViewModel>> ReadExistingAttemptAsync(int examId) =>
            LoadAttemptAsync(examId, null, resumeOnly: true, readOnly: true);

        private async Task<model_Result<ExamPaperViewModel>> LoadAttemptAsync(int examId, string accessCode, bool resumeOnly, bool readOnly)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<ExamPaperViewModel>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel student = verifySession.Data;
            if (!student.IsStudent || !student.Grade.HasValue)
            {
                return model_Result<ExamPaperViewModel>.Fail("Chức năng làm bài kiểm tra chỉ dành cho Học sinh.");
            }

            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), student)
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .FirstOrDefaultAsync(e => e.Id == examId && e.IsPublished && e.Grade == student.Grade.Value);

            if (exam == null)
            {
                bool unresolvedAttempt = await _db.ExamAttempts.AsNoTracking().AnyAsync(a =>
                    a.ExamId == examId && a.StudentId == student.UserId &&
                    a.Status == ExamAttemptStatus.Doing && a.Exam.SchoolId == null);
                return model_Result<ExamPaperViewModel>.Fail(unresolvedAttempt ? ExamSchoolUnavailable :
                    "Không thể bắt đầu hoặc tiếp tục: đề kiểm tra không khả dụng.");
            }

            var activeQuestions = exam.ExamQuestions
                .Where(eq => eq.Question != null && eq.Question.IsActive)
                .OrderBy(eq => eq.OrderIndex)
                .ToList();

            DateTime now = _clock.LegacyLocalNow();

            var activeAttempt = await FindActiveAttemptAsync(examId, student.UserId);

            if (activeAttempt != null)
            {
                // A teacher may retire the final live question after this pupil
                // started. Resume the original immutable paper, never fabricate a
                // missing legacy question from the empty current pool.
                if (activeQuestions.Count == 0 && !HasCompletePinnedPaper(activeAttempt.Answers))
                    return model_Result<ExamPaperViewModel>.Fail("Bài làm lịch sử chưa có đầy đủ câu hỏi đã chốt. Hãy liên hệ giáo viên để xác minh.");

                if (readOnly)
                {
                    // Expiry finalization is a write and is only requested by POST or the worker.
                    if (!AcceptsAnswers(activeAttempt, now))
                        return model_Result<ExamPaperViewModel>.Fail("Bài đã hết giờ. Vui lòng mở danh sách để xác nhận xem kết quả.");
                    return model_Result<ExamPaperViewModel>.Success(
                        BuildExamPaperViewModel(exam, activeAttempt, activeQuestions, _questionStrategyFactory, now));
                }
                return await ResumeAttemptAsync(exam, activeAttempt, activeQuestions);
            }

            if (activeQuestions.Count == 0)
                return model_Result<ExamPaperViewModel>.Fail("Đề kiểm tra này chưa có câu hỏi nào.");

            if (resumeOnly || readOnly)
            {
                var latestResult = await StudentFinalizedAttempts(_db.ExamAttempts.AsNoTracking(), student)
                    .Where(a => a.ExamId == examId)
                    .OrderByDescending(a => a.SubmitTime).ThenByDescending(a => a.Id)
                    .Select(a => (int?)a.Id).FirstOrDefaultAsync();
                return latestResult.HasValue
                    ? model_Result<ExamPaperViewModel>.Success(new ExamPaperViewModel { AttemptId = latestResult.Value, IsFinalized = true })
                    : model_Result<ExamPaperViewModel>.Fail("Không còn lượt làm bài đang diễn ra.");
            }

            if (!string.IsNullOrWhiteSpace(exam.AccessCode))
            {
                var check = await RoomCodeAttemptLimiter.CheckAsync(_db, student.UserId, examId, exam.AccessCode, accessCode);
                if (check == RoomCodeAttemptLimiter.Decision.Unavailable)
                    return model_Result<ExamPaperViewModel>.Fail("Hệ thống kiểm tra mã đang bận. Vui lòng thử lại sau.");
                if (check == RoomCodeAttemptLimiter.Decision.Throttled)
                    return model_Result<ExamPaperViewModel>.Fail("Bạn đã nhập mã quá nhiều lần. Vui lòng thử lại sau ít phút.");
                if (check != RoomCodeAttemptLimiter.Decision.Allowed)
                    return model_Result<ExamPaperViewModel>.Fail(
                        "Mã kỳ kiểm tra không chính xác hoặc chưa được nhập. Vui lòng hỏi giáo viên để lấy mã vào phòng thi.");
            }

            var attempts = _db.ExamAttempts.Where(a => a.ExamId == examId && a.StudentId == student.UserId);
            var orderedExamQuestions = BuildAttemptQuestionList(exam, activeQuestions);
            if (orderedExamQuestions == null)
                return model_Result<ExamPaperViewModel>.Fail("Ma trận đề kiểm tra lịch sử không hợp lệ. Hãy liên hệ giáo viên để xác minh.");
            var practiceQuestionIds = orderedExamQuestions.Where(eq => ExamPracticeRules.IsPractice(eq.Question.QuestionType))
                .Select(eq => eq.QuestionId).ToList();
            var isolationLevel = practiceQuestionIds.Count > 0 ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted;
            ExamAttempt newAttempt = null;
            using (LoadMetrics.MeasureTransaction())
            using (var transaction = _db.Database.BeginTransaction(isolationLevel))
            {
                try
                {
                    if (await LockAttemptStartAsync(examId, student.UserId) < 0)
                    {
                        return model_Result<ExamPaperViewModel>.Fail("Hệ thống đang xử lý lượt làm bài của bạn. Vui lòng thử lại.");
                    }

                    activeAttempt = await FindActiveAttemptAsync(examId, student.UserId);
                    if (activeAttempt == null)
                    {
                        int completedAttemptsCount = await CountedAttempts(attempts).CountAsync();
                        if (exam.MaxAttempts > 0 && completedAttemptsCount >= exam.MaxAttempts)
                        {
                            return model_Result<ExamPaperViewModel>.Fail($"Bạn đã sử dụng hết số lượt làm bài cho phép ({exam.MaxAttempts} lượt).");
                        }

                        if (orderedExamQuestions.Count == 0)
                            return model_Result<ExamPaperViewModel>.Fail("Không còn câu hỏi khả dụng theo ma trận của đề kiểm tra.");
                        if (orderedExamQuestions.Any(eq => !QuestionJson.KeyMatchesOptions(eq.Question.QuestionType,
                            eq.Question.OptionsJson, eq.Question.AnswerKeyJson)))
                            return model_Result<ExamPaperViewModel>.Fail(InvalidStoredKeyMessage);


                        if (practiceQuestionIds.Count > 0)
                        {
                            var latestQuestions = await _db.Questions.AsNoTracking().Where(q => practiceQuestionIds.Contains(q.Id))
                                .ToDictionaryAsync(q => q.Id);
                            RefreshPracticeQuestionSnapshots(orderedExamQuestions, latestQuestions);
                        }

                        int lastAttemptNumber = await attempts.MaxAsync(a => (int?)a.AttemptNumber) ?? 0;
                        newAttempt = new ExamAttempt
                        {
                            ExamId = exam.Id,
                            StudentId = student.UserId,
                            ClassId = student.ClassId,
                            AttemptNumber = lastAttemptNumber + 1,
                            StartTime = now,
                            ExpiresAt = now.AddMinutes(exam.DurationMinutes > 0 ? exam.DurationMinutes : 45),
                            FocusMonitoringEnabled = exam.EnableFocusMonitoring,
                            TotalScore = 0m,
                            Status = ExamAttemptStatus.Doing
                        };

                        _db.ExamAttempts.Add(newAttempt);
                        await _db.SaveChangesAsync();

                        foreach (var eq in orderedExamQuestions)
                        {
                            _db.ExamAttemptAnswers.Add(NewPinnedAnswer(newAttempt.Id, eq, now));
                        }

                        await _db.SaveChangesAsync();
                    }
                    transaction.Commit();
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<ExamPaperViewModel>.Fail(SafeErrors.PublicMessage(ex, "Exam.Start", "Không thể khởi tạo lượt làm bài. Vui lòng thử lại."));
                }
            }

            if (activeAttempt != null)
            {
                return await ResumeAttemptAsync(exam, activeAttempt, activeQuestions);
            }

            var paper = BuildExamPaperViewModel(exam, newAttempt, activeQuestions, _questionStrategyFactory, _clock.LegacyLocalNow());
            return model_Result<ExamPaperViewModel>.Success(paper, "Bắt đầu làm bài kiểm tra.");
        }

        private Task<int> LockAttemptStartAsync(int examId, int studentId)
        {
            var resource = FormattableString.Invariant($"ExamAttemptStart:{examId}:{studentId}");
            return _db.Database.SqlQuery<int>(@"
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = @p0, @LockMode = 'Exclusive',
    @LockOwner = 'Transaction', @LockTimeout = 5000;
SELECT @result;", resource).SingleAsync();
        }

        private Task<ExamAttempt> FindActiveAttemptAsync(int examId, int studentId)
        {
            return _db.ExamAttempts
                .AsNoTracking()
                .Include(a => a.Answers)
                .OrderByDescending(a => a.ExpiresAt)
                .FirstOrDefaultAsync(a =>
                    a.ExamId == examId &&
                    a.StudentId == studentId &&
                    a.Status == ExamAttemptStatus.Doing);
        }

        private async Task<model_Result<ExamPaperViewModel>> ResumeAttemptAsync(
            Exam exam, ExamAttempt activeAttempt, List<ExamQuestion> activeQuestions)
        {
            if (AcceptsAnswers(activeAttempt, _clock.LegacyLocalNow()))
            {
                var resumedPaper = BuildExamPaperViewModel(exam, activeAttempt, activeQuestions, _questionStrategyFactory, _clock.LegacyLocalNow());
                return model_Result<ExamPaperViewModel>.Success(resumedPaper, "Đã khôi phục bài làm đang diễn ra của bạn.");
            }

            var finalized = await SubmitAndGradeExamAsync(new SubmitExamInputModel
            {
                AttemptId = activeAttempt.Id,
                IsTimeoutAutoSubmit = true
            });

            return finalized.IsSuccess
                ? model_Result<ExamPaperViewModel>.Success(new ExamPaperViewModel { AttemptId = activeAttempt.Id, IsFinalized = true })
                : model_Result<ExamPaperViewModel>.Fail(finalized.Message);
        }

        public async Task<model_Result<int>> GetRemainingTimeAsync(int attemptId, UserSessionModel student)
        {
            if (student == null || !student.IsStudent)
            {
                return model_Result<int>.Fail("Không tìm thấy lượt làm bài của bạn.");
            }

            var attempt = await _db.ExamAttempts.AsNoTracking()
                .Where(a => a.Id == attemptId && a.StudentId == student.UserId)
                .Select(a => new { a.Status, a.ExpiresAt, a.Exam.SchoolId })
                .FirstOrDefaultAsync();

            return attempt == null
                ? model_Result<int>.Fail("Không tìm thấy lượt làm bài của bạn.")
                : !attempt.SchoolId.HasValue ? model_Result<int>.Fail(ExamSchoolUnavailable)
                : !AccessScopeService.CanAccessExamSchool(student, attempt.SchoolId)
                    ? model_Result<int>.Fail("Không tìm thấy lượt làm bài của bạn.")
                : model_Result<int>.Success(attempt.Status == ExamAttemptStatus.Doing
                    ? RemainingSeconds(attempt.ExpiresAt, _clock.LegacyLocalNow()) : 0);
        }

        internal async Task<model_Result<int>> LogFocusEventsAsync(LogFocusEventsInputModel input, UserSessionModel student)
        {
            if (student?.IsStudent != true)
                return model_Result<int>.Fail("Chỉ học sinh mới có thể gửi dữ liệu giám sát.");

            if (input == null || input.AttemptId <= 0)
                return model_Result<int>.Fail("Dữ liệu giám sát không hợp lệ (tối đa 50 sự kiện mỗi lần).");

            using (var transaction = _db.Database.BeginTransaction())
            {
                var attempt = await LockStudentAttemptAsync(input.AttemptId, student);
                var now = _clock.LegacyLocalNow();
                if (attempt == null || !attempt.FocusMonitoringEnabled || !AcceptsAnswers(attempt, now))
                    return model_Result<int>.Fail("Lượt thi không còn hoạt động hoặc không bật giám sát.");

                // Attempt times are stored in the server's local time.
                var events = NormalizeFocusEvents(input, attempt.StartTime.ToUniversalTime(), now.ToUniversalTime());
                if (events == null)
                    return model_Result<int>.Fail("Dữ liệu giám sát không hợp lệ (tối đa 50 sự kiện mỗi lần).");

                var inserted = events.Count == 0 ? 0 : await InsertFocusEventsAsync(attempt.Id, events);
                transaction.Commit();
                return model_Result<int>.Success(inserted);
            }
        }

        internal static List<ExamFocusEvent> NormalizeFocusEvents(LogFocusEventsInputModel input, DateTime attemptStartUtc, DateTime nowUtc)
        {
            if (input == null || input.AttemptId <= 0)
                return null;

            var events = input.Events;
            if (input.EventsJson != null)
            {
                if (input.EventsJson.Length > 65536)
                    return null;
                try
                {
                    events = JsonConvert.DeserializeObject<List<ExamFocusEventInputModel>>(input.EventsJson,
                        new JsonSerializerSettings { MaxDepth = 8, TypeNameHandling = TypeNameHandling.None });
                }
                catch (JsonException)
                {
                    return null;
                }

                if (events == null)
                    return null;
            }

            if (events?.Count > 50)
                return null;

            var normalized = new List<ExamFocusEvent>();
            if (events == null)
                return normalized;

            var maxElapsedSeconds = (int)Math.Max(0, Math.Min(86400, Math.Ceiling((nowUtc - attemptStartUtc).TotalSeconds)));
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in events)
            {
                var key = entry?.ClientEventId?.Trim();
                if (string.IsNullOrEmpty(key) || key.Length > 64 ||
                    (entry.EventType != ExamFocusEvent.TabHidden && entry.EventType != ExamFocusEvent.DevToolsDetected))
                    return null;

                if (!keys.Add(key))
                    continue;

                var occurredAtUtc = entry.OccurredAtUtc?.UtcDateTime ?? nowUtc;
                normalized.Add(new ExamFocusEvent
                {
                    ClientEventId = key,
                    EventType = entry.EventType,
                    OccurredAtUtc = occurredAtUtc > nowUtc || attemptStartUtc > nowUtc ? nowUtc
                        : occurredAtUtc < attemptStartUtc ? attemptStartUtc : occurredAtUtc,
                    DurationSeconds = entry.DurationSeconds.HasValue
                        ? (int?)Math.Max(0, Math.Min(maxElapsedSeconds, entry.DurationSeconds.Value)) : null,
                    Note = ExamPracticeRules.Truncate(entry.Note, 250)
                });
            }
            return normalized;
        }

        private Task<int> InsertFocusEventsAsync(int attemptId, List<ExamFocusEvent> events)
        {
            var sql = new StringBuilder("DECLARE @inserted int = 0;\n");
            var parameters = new List<object> { new SqlParameter("@attemptId", attemptId) };
            for (var i = 0; i < events.Count; i++)
            {
                var entry = events[i];
                var suffix = i.ToString(CultureInfo.InvariantCulture);
                sql.AppendFormat(CultureInfo.InvariantCulture, @"
INSERT INTO dbo.ExamFocusEvents (ExamAttemptId, ClientEventId, EventType, OccurredAtUtc, DurationSeconds, Note)
SELECT @attemptId, @eventId{0}, @type{0}, @time{0}, @duration{0}, @note{0}
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.ExamFocusEvents WHERE ExamAttemptId = @attemptId AND ClientEventId = @eventId{0}
);
SET @inserted += @@ROWCOUNT;
", suffix);
                parameters.Add(new SqlParameter("@eventId" + suffix, SqlDbType.NVarChar, 64) { Value = entry.ClientEventId });
                parameters.Add(new SqlParameter("@type" + suffix, SqlDbType.NVarChar, 32) { Value = entry.EventType });
                parameters.Add(new SqlParameter("@time" + suffix, SqlDbType.DateTime2) { Value = entry.OccurredAtUtc });
                parameters.Add(new SqlParameter("@duration" + suffix, SqlDbType.Int) { Value = (object)entry.DurationSeconds ?? DBNull.Value });
                parameters.Add(new SqlParameter("@note" + suffix, SqlDbType.NVarChar, 250) { Value = (object)entry.Note ?? DBNull.Value });
            }

            sql.Append("SELECT @inserted;");
            return _db.Database.SqlQuery<int>(sql.ToString(), parameters.ToArray()).SingleAsync();
        }

        public Task<model_Result<string>> SaveSingleAnswerAsync(SaveAnswerInputModel input) =>
            SaveSingleAnswerAsync(input, null);

        internal async Task<model_Result<string>> SaveSingleAnswerAsync(SaveAnswerInputModel input, UserSessionModel verifiedStudent)
        {
            if (input == null || !input.AttemptId.HasValue || !input.QuestionId.HasValue)
            {
                return model_Result<string>.Fail("Dữ liệu lưu câu trả lời không hợp lệ.");
            }

            var verifySession = await ResolveWriteSessionAsync(verifiedStudent, forceDbCheck: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<string>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            if (!ValidAnswerRevision(input.ExpectedAnswerRevision))
                return model_Result<string>.Fail("Phiên bản câu trả lời không hợp lệ. Vui lòng tải lại trang.", "conflict");

            var result = await _answerService.WriteAnswerAsync(input.AttemptId.Value, input.QuestionId.Value, verifySession.Data,
                input.StudentAnswerJson, isFlagged: null, expectedRevision: input.ExpectedAnswerRevision);
            return result.Outcome == AnswerWriteOutcome.Saved
                ? model_Result<string>.Success(result.AnswerRevision.Value.ToString(CultureInfo.InvariantCulture), "Đã lưu câu trả lời.")
                : model_Result<string>.Fail(AnswerWriteError(result.Outcome, isFlag: false),
                    result.Outcome == AnswerWriteOutcome.Conflict ? "conflict" : null);
        }

        public Task<model_Result<bool>> ToggleFlagQuestionAsync(ToggleFlagQuestionInputModel input) =>
            ToggleFlagQuestionAsync(input, null);

        internal async Task<model_Result<bool>> ToggleFlagQuestionAsync(ToggleFlagQuestionInputModel input, UserSessionModel verifiedStudent)
        {
            if (input == null || !input.AttemptId.HasValue || !input.QuestionId.HasValue)
            {
                return model_Result<bool>.Fail("Dữ liệu đánh dấu câu hỏi không hợp lệ.");
            }

            var verifySession = await ResolveWriteSessionAsync(verifiedStudent, forceDbCheck: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var result = await _answerService.WriteAnswerAsync(input.AttemptId.Value, input.QuestionId.Value, verifySession.Data,
                answerJson: null, isFlagged: input.IsFlagged);
            return result.Outcome == AnswerWriteOutcome.Saved
                ? model_Result<bool>.Success(input.IsFlagged,
                    input.IsFlagged ? "Đã đánh dấu câu cần xem lại." : "Đã bỏ đánh dấu câu hỏi.")
                : model_Result<bool>.Fail(AnswerWriteError(result.Outcome, isFlag: true));
        }

        private static string AnswerWriteError(AnswerWriteOutcome outcome, bool isFlag)
        {
            switch (outcome)
            {
                case AnswerWriteOutcome.SchoolUnavailable:
                    return ExamSchoolUnavailable;
                case AnswerWriteOutcome.Submitted:
                    return isFlag ? "Bài kiểm tra này đã được nộp." : "Bài kiểm tra này đã được nộp, không thể chỉnh sửa thêm.";
                case AnswerWriteOutcome.Expired:
                    return isFlag ? "Đã hết thời gian làm bài." : "Đã hết thời gian làm bài. Câu trả lời chưa được lưu.";
                case AnswerWriteOutcome.MissingQuestion:
                    return "Câu hỏi không thuộc đề kiểm tra này.";
                case AnswerWriteOutcome.InvalidPayload:
                    return "Dữ liệu câu trả lời không hợp lệ. Bản nháp đã lưu không thay đổi.";
                case AnswerWriteOutcome.Conflict:
                    return "Đáp án đã thay đổi ở phiên khác. Bản nháp được giữ lại; hãy tải lại trang và kiểm tra đáp án trước khi sửa tiếp.";
                default:
                    return "Không tìm thấy lượt làm bài của bạn.";
            }
        }

        public async Task<model_Result<ExamPaperViewModel>> BuildExamPreviewForTeacherAsync(int examId, UserSessionModel currentUser)
        {
            if (examId <= 0)
            {
                return model_Result<ExamPaperViewModel>.Fail("Mã đề kiểm tra không hợp lệ.");
            }

            if (currentUser == null || !currentUser.IsTeacher)
            {
                return model_Result<ExamPaperViewModel>.Fail("Chức năng xem thử đề chỉ dành cho Giáo viên.");
            }

            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .FirstOrDefaultAsync(e => e.Id == examId);

            if (exam == null)
            {
                return model_Result<ExamPaperViewModel>.Fail("Không tìm thấy đề kiểm tra hoặc bạn không có quyền xem thử đề này.");
            }

            if (!CanTeacherPreviewExam(currentUser, exam.SchoolId, exam.SubjectId, _accessScope))
            {
                return model_Result<ExamPaperViewModel>.Fail("Bạn không có quyền xem thử đề kiểm tra thuộc trường hoặc môn học khác.");
            }

            var activeQuestions = exam.ExamQuestions
                .Where(eq => eq.Question != null && eq.Question.IsActive)
                .OrderBy(eq => eq.OrderIndex)
                .ToList();

            if (activeQuestions.Count == 0)
            {
                return model_Result<ExamPaperViewModel>.Fail("Đề kiểm tra hiện chưa có câu hỏi nào đang hoạt động để xem thử.");
            }

            var selectedQuestions = BuildAttemptQuestionList(exam, activeQuestions);
            if (selectedQuestions == null)
                return model_Result<ExamPaperViewModel>.Fail("Ma trận đề kiểm tra lịch sử không hợp lệ. Hãy xác minh ma trận trước khi xem thử.");
            var paper = BuildPreviewExamPaperViewModel(exam, selectedQuestions, _questionStrategyFactory, _clock.LegacyLocalNow());
            return model_Result<ExamPaperViewModel>.Success(paper, "Đang mở chế độ xem thử đề kiểm tra.");
        }

        public async Task<model_Result<TeacherPreviewGradeResultViewModel>> GradeExamPreviewAsync(
            TeacherPreviewGradeInputModel input,
            UserSessionModel currentUser)
        {
            if (input == null || input.ExamId <= 0)
            {
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Dữ liệu chấm thử không hợp lệ.");
            }

            if (currentUser == null || !currentUser.IsTeacher)
            {
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Chức năng chấm thử chỉ dành cho Giáo viên.");
            }

            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .FirstOrDefaultAsync(e => e.Id == input.ExamId);

            if (exam == null)
            {
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Không tìm thấy đề kiểm tra hoặc bạn không có quyền xem thử đề này.");
            }

            if (!CanTeacherPreviewExam(currentUser, exam.SchoolId, exam.SubjectId, _accessScope))
            {
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Bạn không có quyền chấm thử đề kiểm tra thuộc trường hoặc môn học khác.");
            }

            var activeQuestions = exam.ExamQuestions
                .Where(eq => eq.Question != null && eq.Question.IsActive)
                .ToList();

            if (!ExamQuestionMatrix.TryParse(exam.QuestionMatrixJson, out _))
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Ma trận đề kiểm tra lịch sử không hợp lệ. Hãy xác minh ma trận trước khi chấm thử.");
            if (!ValidPreviewAnswers(activeQuestions, input.Answers))
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail("Dữ liệu chấm thử không hợp lệ.");
            if (activeQuestions.Any(eq => !QuestionJson.KeyMatchesOptions(eq.Question.QuestionType,
                eq.Question.OptionsJson, eq.Question.AnswerKeyJson)))
                return model_Result<TeacherPreviewGradeResultViewModel>.Fail(InvalidStoredKeyMessage);
            var graded = GradePreviewQuestions(exam.Id, activeQuestions, input.Answers, _questionStrategyFactory);
            return model_Result<TeacherPreviewGradeResultViewModel>.Success(graded, "Đã chấm thử trong bộ nhớ (không lưu lượt thi).");
        }

        internal Task<model_Result<UserSessionModel>> ResolveWriteSessionAsync(UserSessionModel verifiedStudent, bool forceDbCheck) =>
            verifiedStudent == null
                ? _authVerificationService.VerifyActiveSessionAsync(forceDbCheck, requireCompletedProfile: true)
                : Task.FromResult(model_Result<UserSessionModel>.Success(verifiedStudent));

        public Task<model_Result<ExamSubmissionReceipt>> SubmitAndGradeExamAsync(SubmitExamInputModel input) =>
            SubmitAndGradeExamAsync(input, null);

        internal async Task<model_Result<ExamSubmissionReceipt>> SubmitAndGradeExamAsync(SubmitExamInputModel input, UserSessionModel verifiedStudent)
        {
            if (input == null || !input.AttemptId.HasValue)
            {
                return model_Result<ExamSubmissionReceipt>.Fail("Yêu cầu nộp bài không hợp lệ.");
            }

            var verifySession = await ResolveWriteSessionAsync(verifiedStudent, forceDbCheck: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<ExamSubmissionReceipt>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            bool queuedCapture = false;
            bool finalizedNow = false;
            ExamSubmissionReceipt receipt;
            using (LoadMetrics.MeasureTransaction())
            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    var attempt = await LockStudentAttemptAsync(input.AttemptId.Value, verifySession.Data);
                    if (attempt == null)
                    {
                        return model_Result<ExamSubmissionReceipt>.Fail("Không tìm thấy lượt làm bài.");
                    }

                    if (!attempt.Exam.SchoolId.HasValue)
                        return model_Result<ExamSubmissionReceipt>.Fail(ExamSchoolUnavailable);

                    if (attempt.Status == ExamAttemptStatus.Doing)
                    {
                        DateTime now = _clock.LegacyLocalNow();
                        bool hasExpired = HasExpired(attempt, now);
                        if (input.IsTimeoutAutoSubmit && !hasExpired)
                        {
                            return model_Result<ExamSubmissionReceipt>.Fail(
                                "Bài kiểm tra chưa hết giờ. Vui lòng tải lại trang để đồng bộ đồng hồ.");
                        }

                        await _db.Entry(attempt).Collection(a => a.Answers).LoadAsync();
                        // A fully pinned ordinary attempt already has every question type and score
                        // needed for grading. Keep the existing current-practice lookup and capture
                        // logic in GradeAndFinalizeAttemptInternalAsync, including legacy anomalies.
                        var examQuestions = CanGradeOrdinarySubmissionFromPinnedAnswers(attempt.Answers)
                            ? new List<ExamQuestion>()
                            : await _db.ExamQuestions
                                .Include(eq => eq.Question)
                                .AsNoTracking()
                                .Where(eq => eq.ExamId == attempt.ExamId)
                                .ToListAsync();

                        // A malformed historical key is not a wrong student answer. Fail before mutating drafts
                        // or computing a zero score. Existing submitted results are never automatically regraded.
                        var practiceAnswerIds = await CurrentPracticeAnswerIdsAsync(attempt);
                        EnsureGradableAnswers(attempt, examQuestions, practiceAnswerIds);
                        if (AcceptsAnswers(attempt, now) && input.FinalAnswers != null)
                        {
                            var answerLookup = attempt.Answers.ToDictionary(a => a.QuestionId, a => a);
                            var liveTypes = examQuestions.Where(eq => eq.Question != null)
                                .ToDictionary(eq => eq.QuestionId, eq => eq.Question.QuestionType);
                            bool validBatch = ValidFinalAnswerBatch(input.FinalAnswers);
                            if (!validBatch && !hasExpired)
                                return model_Result<ExamSubmissionReceipt>.Fail("Dữ liệu câu trả lời gửi kèm không hợp lệ. Bản nháp đã lưu không thay đổi.");
                            // On timeout, discard a structurally invalid batch in its entirety; grade the
                            // last committed answers. A bad/stale client must not prevent the timed receipt.
                            bool conflict = false;
                            foreach (var finalAns in validBatch ? input.FinalAnswers : Enumerable.Empty<SaveAnswerInputModel>())
                            {
                                if (finalAns?.QuestionId is int questionId &&
                                    finalAns.AttemptId == attempt.Id &&
                                    answerLookup.TryGetValue(questionId, out ExamAttemptAnswer dbAns) &&
                                    FinalAnswerMatchesQuestion(dbAns, finalAns, liveTypes) &&
                                    TryApplyFinalAnswer(dbAns, finalAns, now))
                                    continue;

                                conflict = true;
                            }

                            // While time remains, do not silently grade stale local answers. The entire
                            // transaction is discarded; the user can reload and review their draft.
                            // At timeout preserve the last committed DB answer for conflicting questions.
                            if (conflict && !hasExpired)
                                return model_Result<ExamSubmissionReceipt>.Fail(
                                    "Một hoặc nhiều đáp án đã thay đổi ở phiên khác. Bản nháp chưa bị xóa; hãy tải lại trang, kiểm tra lại đáp án rồi nộp bài.");

                        }

                        if (attempt.FocusMonitoringEnabled && input.FocusEventsJson != null && AcceptsAnswers(attempt, now))
                        {
                            var departures = NormalizeFocusEvents(new LogFocusEventsInputModel
                            {
                                AttemptId = attempt.Id,
                                EventsJson = input.FocusEventsJson
                            }, attempt.StartTime.ToUniversalTime(), now.ToUniversalTime());
                            if (departures != null)
                            {
                                departures.RemoveAll(entry => entry.EventType != ExamFocusEvent.TabHidden);
                                if (departures.Count > 0)
                                    await InsertFocusEventsAsync(attempt.Id, departures);
                            }
                        }

                        queuedCapture = await GradeAndFinalizeAttemptInternalAsync(attempt, examQuestions, hasExpired, now, practiceAnswerIds);
                        finalizedNow = true;
                    }

                    if (attempt.VoidedAtUtc.HasValue || !CanReviewAttempt(attempt.Status))
                        return model_Result<ExamSubmissionReceipt>.Fail("Không tìm thấy kết quả đã nộp hoặc bạn không có quyền xem.");

                    var maxScores = finalizedNow
                        ? attempt.Answers.Select(a => a.MaxScoreAtStart).ToList()
                        : await _db.ExamAttemptAnswers.Where(a => a.AttemptId == attempt.Id)
                            .Select(a => a.MaxScoreAtStart).ToListAsync();
                    receipt = BuildSubmissionReceipt(attempt, maxScores, attempt.Exam.AllowStudentViewResult);
                    transaction.Commit();
                }
                catch (InvalidQuestionGradeException ex)
                {
                    transaction.Rollback();
                    // This typed exception contains a fixed localized diagnostic only, never payload text.
                    return model_Result<ExamSubmissionReceipt>.Fail(ex.Message);
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<ExamSubmissionReceipt>.Fail(SafeErrors.PublicMessage(ex, "Exam.Submit", "Chưa thể chấm điểm bài thi. Vui lòng thử lại."));
                }
            }

            if (queuedCapture)
                ExamPracticeCaptureWorker.Wake();
            return model_Result<ExamSubmissionReceipt>.Success(receipt);
        }

        internal static ExamSubmissionReceipt BuildSubmissionReceipt(ExamAttempt attempt, IReadOnlyCollection<decimal?> maxScores,
            bool allowStudentViewResult) =>
            ExamReceiptPolicy.BuildSubmissionReceipt(attempt, maxScores, allowStudentViewResult);

        public async Task<model_Result<ExamAttemptResultViewModel>> GetAttemptResultAsync(int attemptId, UserSessionModel currentUser,
            bool includeFocusEvents = true)
        {
            if (currentUser == null)
            {
                return model_Result<ExamAttemptResultViewModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Vui lòng đăng nhập.");
            }

            var query = _db.ExamAttempts.AsNoTracking().Where(a => a.Id == attemptId);
            if (currentUser.IsStudent)
            {
                query = StudentFinalizedAttempts(query, currentUser);
                var receipt = await query.Select(a => new
                    {
                        a.Exam.SchoolId,
                        a.Exam.AllowStudentViewResult,
                        TotalScore = a.Exam.AllowStudentViewResult ? a.TotalScore : 0m,
                        a.SubmitTime,
                        a.Status
                    })
                    .FirstOrDefaultAsync();
                if (receipt != null && (!receipt.AllowStudentViewResult ||
                    !AccessScopeService.CanAccessExamSchool(currentUser, receipt.SchoolId)))
                    return model_Result<ExamAttemptResultViewModel>.Success(BuildReceiptOnly(new ExamAttempt
                    {
                        Id = attemptId, TotalScore = receipt.TotalScore, SubmitTime = receipt.SubmitTime, Status = receipt.Status
                    }, receipt.AllowStudentViewResult));
                int? schoolId = currentUser.SchoolId;
                query = query.Where(a => schoolId.HasValue && a.Exam.SchoolId == schoolId);
            }
            else
            {
                query = await StaffReviewableAttemptsAsync(query, currentUser, allowHistoricalSubjects: true);
                if (query == null)
                    return model_Result<ExamAttemptResultViewModel>.Fail("Bạn không có quyền xem kết quả bài kiểm tra này.");
                if (IsSchoolAdmin(currentUser) && await query.AnyAsync(a => a.Answers.Any(ans =>
                        ans.RequiresManualGrading || ans.Question.QuestionType == QuestionType.CloudPractice ||
                        ans.QuestionTypeAtStart == QuestionType.CloudPractice)))
                    return model_Result<ExamAttemptResultViewModel>.Fail(SchoolAdminPracticeMessage);
            }

            var attempt = await FinalizedResultAttempts(query)
                .Select(currentUser.IsStudent ? StudentAttemptResultProjection : AttemptResultProjection)
                .FirstOrDefaultAsync();

            if (attempt == null)
                return model_Result<ExamAttemptResultViewModel>.Fail("Không tìm thấy kết quả đã nộp hoặc bạn không có quyền xem.");
            // Check the policy in the result projection as well: it may have changed
            // after the preliminary receipt query.
            if (currentUser.IsStudent && !attempt.AllowStudentViewResult)
                return model_Result<ExamAttemptResultViewModel>.Success(BuildAttemptResult(attempt, currentUser, null));
            var artifacts = await ArtifactSummariesAsync(attempt.Result.AttemptId);
            var result = BuildAttemptResult(attempt, currentUser, artifacts);
            if (includeFocusEvents && result.FocusMonitoringEnabled)
            {
                result.FocusEvents = await _db.ExamFocusEvents.AsNoTracking()
                    .Where(e => e.ExamAttemptId == result.AttemptId)
                    .OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Id)
                    .Select(e => new ExamFocusEventViewModel
                    {
                        EventType = e.EventType,
                        OccurredAtUtc = e.OccurredAtUtc,
                        DurationSeconds = e.DurationSeconds,
                        Note = e.Note
                    }).ToListAsync();
            }
            if (currentUser.IsTeacher)
            {
                var manageable = await StaffReviewableAttemptsAsync(_db.ExamAttempts.AsNoTracking()
                    .Where(a => a.Id == attemptId), currentUser);
                result.HistoricalReadOnly = !await manageable.AnyAsync();
                if (!result.HistoricalReadOnly && !result.VoidedAtUtc.HasValue &&
                    result.QuestionReviews.Any(q => q.QuestionType == QuestionType.CloudPractice || q.RequiresManualGrading))
                {
                    result.PracticeNavigation = await LoadPracticeNavigationAsync(result.AttemptId, result.ExamId, result.ClassId, currentUser);
                }
            }
            return model_Result<ExamAttemptResultViewModel>.Success(result);
        }

        public async Task<model_Result<PracticalGradingQueueViewModel>> GetPracticalGradingQueueAsync(
            UserSessionModel currentUser, int? gradeLevel, int? examId, int? classId)
        {
            if (currentUser == null || !currentUser.IsTeacher || !currentUser.SchoolId.HasValue)
                return model_Result<PracticalGradingQueueViewModel>.Fail("Bạn không có quyền chấm bài thực hành.");

            // Read-only grading dashboard/ZIP GETs. The independent expiry worker finalizes
            // abandoned attempts; explicit grade-import POSTs retain their scoped fallback.
            int schoolId = currentUser.SchoolId.Value;
            var assignments = AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(),
                currentUser, _accessScope.GetEffectiveTeacherSubjectId(currentUser), includeArchivedClasses: true);
            var scopedAttempts = await StaffReviewableAttemptsAsync(_db.ExamAttempts.AsNoTracking(), currentUser);
            var reviewable = PracticalGradingReviewableAttempts(scopedAttempts);
            var practiceAnswers = ExamPracticeRules.PracticeAnswers(_db.ExamAttemptAnswers);
            var schoolExams = _db.Exams.AsNoTracking().Where(e => e.SchoolId == schoolId);
            var practicalExams = PracticalGradingExamsInScope(schoolExams, assignments, reviewable, practiceAnswers);
            var queue = new PracticalGradingQueueViewModel
            {
                Grades = await PracticalGradingGrades(assignments, practicalExams).ToListAsync()
            };
            if (!gradeLevel.HasValue || !queue.Grades.Contains(gradeLevel.Value))
                return model_Result<PracticalGradingQueueViewModel>.Success(queue);

            queue.GradeLevel = gradeLevel;
            var grade = (GradeLevel)gradeLevel.Value;
            var pendingAttempts = PendingPracticalGradingAttempts(reviewable.Where(a => a.Exam.Grade == grade), practiceAnswers);

            queue.Exams = await practicalExams.Where(e => e.Grade == grade)
                .OrderBy(e => e.Title).ThenBy(e => e.Id)
                .Select(e => new PracticalGradingExamViewModel
                {
                    ExamId = e.Id,
                    Title = e.Title,
                    PendingAttemptCount = pendingAttempts.Count(a => a.ExamId == e.Id)
                }).ToListAsync();
            if (!examId.HasValue || !queue.Exams.Any(e => e.ExamId == examId.Value))
                return model_Result<PracticalGradingQueueViewModel>.Success(queue);

            queue.ExamId = examId;
            queue.Classes = await assignments.Where(a => schoolExams.Any(e => e.Id == examId.Value &&
                e.SubjectId == a.SubjectId && (a.SchoolClass.Grade == grade ||
                    reviewable.Any(r => r.ExamId == e.Id && (r.ClassId ?? r.Student.ClassId) == a.ClassId))))
                .Select(a => new PracticalGradingClassViewModel { ClassId = a.ClassId, ClassName = a.SchoolClass.ClassName })
                .Distinct().OrderBy(c => c.ClassName).ThenBy(c => c.ClassId).ToListAsync();
            if (classId.HasValue && queue.Classes.Any(c => c.ClassId == classId.Value))
            {
                queue.ClassId = classId;
                pendingAttempts = pendingAttempts.Where(a => (a.ClassId ?? a.Student.ClassId) == classId.Value);
            }

            var pendingAnswers = PendingPracticalGradingAnswers(practiceAnswers);
            var rows = await pendingAttempts.Where(a => a.ExamId == examId.Value)
                .OrderBy(a => a.Student.FullName).ThenBy(a => a.Student.Username).ThenBy(a => a.Id)
                .Select(a => new
                {
                    Attempt = new PracticalGradingAttemptViewModel
                    {
                        AttemptId = a.Id,
                        AttemptNumber = a.AttemptNumber,
                        StudentName = a.Student.FullName,
                        ClassId = a.ClassId ?? a.Student.ClassId,
                        ClassName = a.ClassId.HasValue ? a.SchoolClass.ClassName : a.Student.SchoolClass.ClassName,
                        SubmitTime = a.SubmitTime,
                        PendingPracticeCount = pendingAnswers.Count(ans => ans.AttemptId == a.Id),
                        TotalPracticeCount = practiceAnswers.Count(ans => ans.AttemptId == a.Id),
                        CurrentScore = a.TotalScore
                    },
                    MaxScore = a.Answers.Any(ans => !ans.MaxScoreAtStart.HasValue)
                        ? null : a.Answers.Sum(ans => ans.MaxScoreAtStart),
                    PendingMaxScore = pendingAnswers.Where(ans => ans.AttemptId == a.Id).Sum(ans => ans.MaxScoreAtStart)
                }).ToListAsync();
            foreach (var row in rows)
            {
                row.Attempt.ProvisionalMaxScore = Math.Max(0m, (row.MaxScore ?? 0m) - (row.PendingMaxScore ?? 0m));
                queue.Attempts.Add(row.Attempt);
            }
            return model_Result<PracticalGradingQueueViewModel>.Success(queue);
        }

        internal async Task<model_Result<PracticalGradingQueueViewModel>> GetPendingSubmissionQueueAsync(
            UserSessionModel teacher, int examId, int? classId)
        {
            const string denied = "Bạn không có quyền tải bài chưa chấm của lớp và kỳ kiểm tra này.";
            if (!CanGradePractice(teacher))
                return model_Result<PracticalGradingQueueViewModel>.Fail(denied);

            var grade = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), teacher)
                .Where(e => e.Id == examId).Select(e => (int?)e.Grade).FirstOrDefaultAsync();
            if (!grade.HasValue)
                return model_Result<PracticalGradingQueueViewModel>.Fail(denied);

            var queue = await GetPracticalGradingQueueAsync(teacher, grade, examId, classId);
            return queue.IsSuccess && queue.Data.ExamId == examId && queue.Data.ClassId == classId
                ? queue
                : model_Result<PracticalGradingQueueViewModel>.Fail(denied);
        }

        internal static IQueryable<ExamAttemptAnswer> PendingPracticalGradingAnswers(IQueryable<ExamAttemptAnswer> practiceAnswers)
        {
            return practiceAnswers.Where(a => a.RequiresManualGrading && !a.ManualGradedAt.HasValue);
        }

        internal static IQueryable<ExamAttempt> PracticalGradingReviewableAttempts(IQueryable<ExamAttempt> attempts)
        {
            return FinalizedResultAttempts(attempts).Where(a => !a.VoidedAtUtc.HasValue);
        }

        internal static IQueryable<int> PracticalGradingGrades(IQueryable<TeacherClassAssignment> assignments,
            IQueryable<Exam> practicalExams)
        {
            return assignments.Select(a => (int)a.SchoolClass.Grade)
                .Union(practicalExams.Select(e => (int)e.Grade)).OrderBy(g => g);
        }

        internal static IQueryable<Exam> PracticalGradingExamsInScope(IQueryable<Exam> schoolExams,
            IQueryable<TeacherClassAssignment> assignments, IQueryable<ExamAttempt> reviewable,
            IQueryable<ExamAttemptAnswer> practiceAnswers)
        {
            return schoolExams.Where(e =>
                (assignments.Any(a => a.SubjectId == e.SubjectId && a.SchoolClass.Grade == e.Grade) &&
                    e.ExamQuestions.Any(q => q.Question.QuestionType == QuestionType.CloudPractice)) ||
                reviewable.Any(a => a.ExamId == e.Id && practiceAnswers.Any(ans => ans.AttemptId == a.Id)));
        }

        internal static IQueryable<ExamAttempt> PendingPracticalGradingAttempts(IQueryable<ExamAttempt> reviewable,
            IQueryable<ExamAttemptAnswer> practiceAnswers)
        {
            var practical = reviewable.Where(a => practiceAnswers.Any(ans => ans.AttemptId == a.Id));
            var pending = PendingPracticalGradingAnswers(practiceAnswers);
            return practical.Where(a => pending.Any(ans => ans.AttemptId == a.Id) &&
                !practical.Any(other => other.ExamId == a.ExamId && other.StudentId == a.StudentId &&
                    (other.SubmitTime > a.SubmitTime || (other.SubmitTime.HasValue && !a.SubmitTime.HasValue) ||
                        ((other.SubmitTime == a.SubmitTime || (!other.SubmitTime.HasValue && !a.SubmitTime.HasValue)) &&
                            other.Id > a.Id))));
        }

        internal sealed class PracticeNavigationCandidate
        {
            public int AttemptId { get; set; }
            public int StudentId { get; set; }
            public string StudentName { get; set; }
            public string Username { get; set; }
            public DateTime? SubmitTime { get; set; }
            public int PendingPracticeCount { get; set; }
        }

        private async Task<ExamPracticeNavigationViewModel> LoadPracticeNavigationAsync(
            int currentAttemptId, int examId, int? classId, UserSessionModel currentUser)
        {
            var baseQuery = PracticalGradingReviewableAttempts(_db.ExamAttempts.AsNoTracking().Where(a => a.ExamId == examId));
            if (classId.HasValue)
            {
                int targetClassId = classId.Value;
                baseQuery = baseQuery.Where(a => a.ClassId == targetClassId || (!a.ClassId.HasValue && a.Student.ClassId == targetClassId));
            }
            var scoped = await StaffReviewableAttemptsAsync(baseQuery, currentUser);
            if (scoped == null) return null;

            var practiceAnswers = ExamPracticeRules.PracticeAnswers(_db.ExamAttemptAnswers);
            var candidates = await scoped
                .Where(a => practiceAnswers.Any(ans => ans.AttemptId == a.Id))
                .Select(a => new PracticeNavigationCandidate
                {
                    AttemptId = a.Id,
                    StudentId = a.StudentId,
                    StudentName = a.Student == null ? null : a.Student.FullName,
                    Username = a.Student == null ? null : a.Student.Username,
                    SubmitTime = a.SubmitTime,
                    PendingPracticeCount = practiceAnswers.Count(ans => ans.AttemptId == a.Id && ans.RequiresManualGrading && !ans.ManualGradedAt.HasValue)
                })
                .ToListAsync();

            return BuildPracticeNavigation(currentAttemptId, classId, candidates);
        }

        internal static ExamPracticeNavigationViewModel BuildPracticeNavigation(
            int currentAttemptId, int? classId, IEnumerable<PracticeNavigationCandidate> candidates)
        {
            var latestPerStudent = (candidates ?? Enumerable.Empty<PracticeNavigationCandidate>())
                .GroupBy(c => c.StudentId)
                .Select(g => g.OrderByDescending(c => c.SubmitTime).ThenByDescending(c => c.AttemptId).First())
                .OrderBy(c => c.StudentName)
                .ThenBy(c => c.Username)
                .ThenBy(c => c.AttemptId)
                .ToList();

            int total = latestPerStudent.Count;
            int pending = latestPerStudent.Count(c => c.PendingPracticeCount > 0);
            int currentIndex = latestPerStudent.FindIndex(c => c.AttemptId == currentAttemptId);

            PracticeNavigationCandidate prev = currentIndex > 0 ? latestPerStudent[currentIndex - 1] : null;
            PracticeNavigationCandidate next = null;
            bool nextIsPending = false;

            if (total > 0)
            {
                int startAfter = currentIndex >= 0 ? currentIndex + 1 : 0;
                for (int i = startAfter; i < total; i++)
                {
                    if (latestPerStudent[i].AttemptId != currentAttemptId && latestPerStudent[i].PendingPracticeCount > 0)
                    {
                        next = latestPerStudent[i];
                        nextIsPending = true;
                        break;
                    }
                }
                if (next == null && currentIndex > 0)
                {
                    for (int i = 0; i < currentIndex; i++)
                    {
                        if (latestPerStudent[i].PendingPracticeCount > 0)
                        {
                            next = latestPerStudent[i];
                            nextIsPending = true;
                            break;
                        }
                    }
                }
                if (next == null && currentIndex >= 0 && currentIndex + 1 < total)
                {
                    next = latestPerStudent[currentIndex + 1];
                }
                else if (next == null && currentIndex < 0)
                {
                    next = latestPerStudent.FirstOrDefault(c => c.AttemptId != currentAttemptId);
                }
            }

            return new ExamPracticeNavigationViewModel
            {
                ClassId = classId,
                PrevAttemptId = prev?.AttemptId,
                PrevStudentName = prev?.StudentName,
                NextAttemptId = next?.AttemptId,
                NextStudentName = next?.StudentName,
                NextIsPending = nextIsPending,
                CurrentPosition = currentIndex >= 0 ? currentIndex + 1 : 0,
                TotalPracticeAttempts = total,
                GradedPracticeAttempts = total - pending,
                PendingPracticeAttempts = pending
            };
        }

        /// <summary>
        /// Phạm vi lượt thi giáo viên/quản trị được xem và chấm (cùng quy tắc với trang kết quả). Null nếu không có quyền.
        /// </summary>
        internal Task<IQueryable<ExamAttempt>> StaffReviewableAttemptsAsync(IQueryable<ExamAttempt> query,
            UserSessionModel currentUser, bool allowHistoricalSubjects = false)
        {
            if (AccessScopeService.IsSystemAdmin(currentUser))
                return Task.FromResult(query);
            if (!currentUser.SchoolId.HasValue || (!currentUser.IsAdmin && !currentUser.IsTeacher))
                return Task.FromResult<IQueryable<ExamAttempt>>(null);
            if (currentUser.IsTeacher)
            {
                var rows = _db.TeacherClassAssignments.AsNoTracking();
                var assignments = allowHistoricalSubjects
                    ? AccessScopeService.HistoricalTeachingAssignments(rows, currentUser)
                    : AccessScopeService.TeachingAssignments(rows, currentUser,
                        _accessScope.GetEffectiveTeacherSubjectId(currentUser), includeArchivedClasses: true);
                return Task.FromResult(TeacherReviewableAttempts(query, _db.StudentClassHistories,
                    currentUser.SchoolId.Value, assignments));
            }
            return Task.FromResult(AccessScopeService.ExamAttemptsInSchool(query, currentUser.SchoolId.Value)
                .Where(a => a.Student.Role == UserRole.Student));
        }

        internal static IQueryable<ExamAttempt> TeacherReviewableAttempts(IQueryable<ExamAttempt> attempts,
            IQueryable<StudentClassHistory> histories, int schoolId, IQueryable<TeacherClassAssignment> assignments)
        {
            return AccessScopeService.ExamAttemptsInSchool(attempts, schoolId)
                .Where(a => a.Student.Role == UserRole.Student && assignments.Any(x => x.SubjectId == a.Exam.SubjectId &&
                    (a.ClassId.HasValue
                        ? x.ClassId == a.ClassId.Value
                        : x.ClassId == a.Student.ClassId ||
                          histories.Any(h => h.StudentId == a.StudentId && h.ClassId == x.ClassId))));
        }

        internal static IQueryable<ExamAttempt> FinalizedResultAttempts(IQueryable<ExamAttempt> attempts)
        {
            return attempts.Where(a => CanReviewStatuses.Contains(a.Status));
        }

        public async Task<model_Result<ExamPracticeArtifactFile>> GetPracticeArtifactAsync(int attemptId, int questionId,
            UserSessionModel currentUser)
        {
            if (currentUser == null)
                return model_Result<ExamPracticeArtifactFile>.Fail("Vui lòng đăng nhập.");
            if (IsSchoolAdmin(currentUser))
                return model_Result<ExamPracticeArtifactFile>.Fail(SchoolAdminPracticeMessage);
            var query = _db.ExamAttempts.AsNoTracking().Where(a => a.Id == attemptId);
            bool isStudent = currentUser.IsStudent;
            if (isStudent)
            {
                int? schoolId = currentUser.SchoolId;
                int studentId = currentUser.UserId;
                query = query.Where(a => a.StudentId == studentId && schoolId.HasValue && a.Exam.SchoolId == schoolId &&
                    (a.Status == ExamAttemptStatus.Doing || a.Exam.AllowStudentViewResult));
            }
            else
            {
                query = await StaffReviewableAttemptsAsync(query, currentUser, allowHistoricalSubjects: true);
                if (query == null)
                    return model_Result<ExamPracticeArtifactFile>.Fail("Bạn không có quyền xem bài làm này.");
            }

            // Trong giờ thi học sinh chỉ xem lại ảnh PNG mình vừa nộp; bản thu Drive chỉ có sau khi nộp bài.
            var file = await query.Where(a => CanReviewStatuses.Contains(a.Status) || (isStudent && a.Status == ExamAttemptStatus.Doing))
                .SelectMany(a => _db.ExamPracticeArtifacts.Where(f => f.AttemptId == a.Id && f.QuestionId == questionId &&
                    f.SchoolId == a.Exam.SchoolId && f.StudentId == a.StudentId && (f.Content != null || f.DrawingFileId != null) &&
                    (f.AppType == WorkspaceAppType.DrawIO ||
                        (a.Status != ExamAttemptStatus.Doing && f.CapturedAt != null && f.CaptureError == null))))
                .Select(f => new { f.Content, f.ContentType, f.DrawingFileId })
                .FirstOrDefaultAsync();
            if (file != null && file.Content == null)
            {
                if (_practiceService == null)
                    return model_Result<ExamPracticeArtifactFile>.Fail("Không tải được ảnh sơ đồ từ Google Drive.");
                try
                {
                    return model_Result<ExamPracticeArtifactFile>.Success(new ExamPracticeArtifactFile
                    {
                        Content = await _practiceService.DownloadDrawingAsync(file.DrawingFileId),
                        ContentType = "image/png"
                    });
                }
                catch (Exception)
                {
                    return model_Result<ExamPracticeArtifactFile>.Fail("Không tải được ảnh sơ đồ từ Google Drive.");
                }
            }
            return file == null
                ? model_Result<ExamPracticeArtifactFile>.Fail("Không tìm thấy bài làm thực hành.")
                : model_Result<ExamPracticeArtifactFile>.Success(new ExamPracticeArtifactFile { Content = file.Content, ContentType = file.ContentType });
        }

        public async Task<model_Result<bool>> RecheckPracticeAsync(int attemptId, int questionId, UserSessionModel currentUser)
        {
            if (!CanGradePractice(currentUser))
                return model_Result<bool>.Fail("Chỉ giáo viên phụ trách lớp và môn của bài thi mới được xác minh lại.");

            var scoped = await StaffReviewableAttemptsAsync(_db.ExamAttempts.AsNoTracking().Where(a => a.Id == attemptId), currentUser);
            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync();
                var attempt = await scoped.Where(a => !a.VoidedAtUtc.HasValue && CanReviewStatuses.Contains(a.Status))
                    .Select(a => new { a.SubmitTime, a.ExpiresAt, a.Exam.SchoolId, a.StudentId })
                    .FirstOrDefaultAsync();
                if (attempt == null)
                    return model_Result<bool>.Fail("Không tìm thấy lượt thi đã nộp hoặc bạn không có quyền xác minh.");

                var artifact = await _db.ExamPracticeArtifacts.FirstOrDefaultAsync(a => a.AttemptId == attemptId &&
                    a.QuestionId == questionId && a.SchoolId == attempt.SchoolId && a.StudentId == attempt.StudentId &&
                    a.AppType != WorkspaceAppType.DrawIO && a.CloudFileId != null &&
                    a.PermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix));
                if (artifact == null)
                    return model_Result<bool>.Fail("Không tìm thấy tệp Google Drive cần xác minh lại.");

                if (ExamPracticeCaptureWorker.HasCaptureEvidence(artifact) && artifact.SubmittedViewerVerifiedAtUtc.HasValue &&
                    string.IsNullOrWhiteSpace(artifact.SubmittedViewerError))
                    return model_Result<bool>.Success(true);

                await ExamPracticeCaptureOutbox.EnqueueAsync(_db, artifact, attempt.SubmitTime, attempt.ExpiresAt,
                    capture: true, retryFailed: true, useLegacyCutoff: true);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
            ExamPracticeCaptureWorker.Wake();
            return model_Result<bool>.Success(false, "Đã yêu cầu xác minh. Vui lòng tải lại trang sau ít phút.");
        }

        public async Task<model_Result<decimal>> GradePracticeAnswerAsync(PracticeGradeInputModel input, UserSessionModel currentUser)
        {
            if (input == null || !CanGradePractice(currentUser))
                return model_Result<decimal>.Fail("Chỉ giáo viên phụ trách lớp và môn của bài thi mới được chấm bài thực hành.");
            if (!input.AttemptId.HasValue || !input.QuestionId.HasValue)
                return model_Result<decimal>.Fail("Dữ liệu chấm điểm không hợp lệ.");
            if ((input.TeacherFeedback ?? string.Empty).Length > 2000)
                return model_Result<decimal>.Fail("Nhận xét không vượt quá 2000 ký tự.");

            var scoped = await StaffReviewableAttemptsAsync(_db.ExamAttempts.Where(a => a.Id == input.AttemptId), currentUser);
            if (scoped == null || !await scoped.AnyAsync(a => CanReviewStatuses.Contains(a.Status)))
                return model_Result<decimal>.Fail("Không tìm thấy lượt thi đã nộp hoặc bạn không có quyền chấm.");

            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", input.AttemptId)
                    .ToListAsync();
                // Reapply the actual class/school/subject predicate after obtaining the write lock.
                var attempt = await scoped.Where(a => CanReviewStatuses.Contains(a.Status)).Include(a => a.Answers).FirstOrDefaultAsync();
                if (attempt == null)
                    return model_Result<decimal>.Fail("Không tìm thấy lượt thi đã nộp hoặc bạn không có quyền chấm.");
                if (attempt.VoidedAtUtc.HasValue)
                    return model_Result<decimal>.Fail(AttemptVoided);
                var answer = attempt.Answers.FirstOrDefault(a => a.QuestionId == input.QuestionId);
                var artifact = (await ArtifactSummariesAsync(attempt.Id, input.QuestionId.Value)).SingleOrDefault();
                string gradeError = TryApplyPracticeGrade(attempt, answer, artifact, input, currentUser.UserId, _clock.LegacyLocalNow());
                if (gradeError != null)
                    return model_Result<decimal>.Fail(gradeError);

                await _db.SaveChangesAsync();
                transaction.Commit();
                return model_Result<decimal>.Success(attempt.TotalScore, "Đã lưu điểm thực hành.");
            }
        }

        public async Task<model_Result<List<ExamPracticeGradeQuestionViewModel>>> GetAttemptPracticeGradeDetailsAsync(
            int? attemptId, UserSessionModel currentUser)
        {
            if (!CanGradePractice(currentUser))
                return model_Result<List<ExamPracticeGradeQuestionViewModel>>.Fail(AttemptGradeTeacherOnly);
            if (!attemptId.HasValue)
                return model_Result<List<ExamPracticeGradeQuestionViewModel>>.Fail("Dữ liệu chấm điểm không hợp lệ.");

            var result = await GetAttemptResultAsync(attemptId.Value, currentUser, includeFocusEvents: false);
            if (!result.IsSuccess)
                return model_Result<List<ExamPracticeGradeQuestionViewModel>>.Fail(result.Message);
            if (result.Data.VoidedAtUtc.HasValue)
                return model_Result<List<ExamPracticeGradeQuestionViewModel>>.Fail(AttemptVoided);
            return model_Result<List<ExamPracticeGradeQuestionViewModel>>.Success(BuildPracticeGradeQuestions(result.Data.QuestionReviews));
        }

        internal static List<ExamPracticeGradeQuestionViewModel> BuildPracticeGradeQuestions(IEnumerable<ExamQuestionReviewViewModel> reviews)
        {
            return reviews.Where(q => q.QuestionType == QuestionType.CloudPractice || q.RequiresManualGrading)
                .Select(q => new ExamPracticeGradeQuestionViewModel
                {
                    QuestionId = q.QuestionId,
                    DisplayOrder = q.DisplayOrder,
                    Title = QuestionIssueReportService.BuildPlainSnippet(q.ContentHtml, 240),
                    Score = q.IsManuallyGraded ? (decimal?)q.EarnedScore : null,
                    MaxScore = q.MaxScore,
                    TeacherFeedback = q.TeacherFeedback,
                    BlockReason = ExamPracticeRules.PracticeGradeBlockReason(q.RequiresManualGrading, q.Artifact, q.MaxScore),
                    HasVerifiedOriginal = q.Artifact?.HasVerifiedOriginal == true,
                    HasDrawing = q.Artifact?.AppType == WorkspaceAppType.DrawIO && q.Artifact.IsVerifiedOnTime
                }).ToList();
        }

        private const string AttemptGradeTeacherOnly = "Chỉ giáo viên phụ trách lớp và môn của bài kiểm tra mới được chấm điểm.";
        private const string AttemptGradeNotFound = "Không tìm thấy lượt thi đã nộp hoặc bạn không có quyền chấm.";
        private const string AttemptVoided = "Lượt thi này đã hủy kết quả.";

        public async Task<model_Result<int>> VoidAttemptAsync(VoidExamAttemptInputModel input, UserSessionModel currentUser)
        {
            if (!CanGradePractice(currentUser))
                return model_Result<int>.Fail("Chỉ giáo viên phụ trách lớp và môn của bài kiểm tra mới được hủy kết quả.");
            if (input == null || !input.AttemptId.HasValue || (input.VoidReason?.Length ?? 0) > 1000)
                return model_Result<int>.Fail("Thông tin hủy kết quả không hợp lệ.");

            int attemptId = input.AttemptId.Value;
            var scoped = await StaffReviewableAttemptsAsync(_db.ExamAttempts.Where(a => a.Id == attemptId), currentUser);
            if (scoped == null || !await scoped.AsNoTracking().AnyAsync())
                return model_Result<int>.Fail("Không tìm thấy lượt thi hoặc bạn không có quyền hủy kết quả.");

            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync();
                var attempt = await scoped.FirstOrDefaultAsync();
                if (attempt == null)
                    return model_Result<int>.Fail("Không tìm thấy lượt thi hoặc bạn không có quyền hủy kết quả.");

                string error = ApplyAttemptVoid(attempt, input.VoidReason, currentUser.UserId, _clock.UtcNow);
                if (error != null)
                    return model_Result<int>.Fail(error);

                await _db.SaveChangesAsync();
                transaction.Commit();
                return model_Result<int>.Success(attempt.Id, "Đã hủy kết quả. Lượt thi này không còn tính vào số lượt làm bài.");
            }
        }

        internal static string ApplyAttemptVoid(ExamAttempt attempt, string reason, int teacherId, DateTime utcNow)
        {
            if (attempt.VoidedAtUtc.HasValue)
                return AttemptVoided;
            if (!CanReviewAttempt(attempt.Status))
                return "Chỉ có thể hủy kết quả của lượt thi đã nộp.";

            attempt.VoidedAtUtc = utcNow;
            attempt.VoidedByUserId = teacherId;
            attempt.VoidReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            return null;
        }

        private Task<IQueryable<ExamAttempt>> GradeableAttemptsAsync(int attemptId, UserSessionModel currentUser)
        {
            return StaffReviewableAttemptsAsync(_db.ExamAttempts.Where(a => a.Id == attemptId &&
                CanReviewStatuses.Contains(a.Status)), currentUser);
        }

        public async Task<model_Result<decimal>> GradeAttemptAsync(ExamAttemptGradeInputModel input, UserSessionModel currentUser)
        {
            if (!CanGradePractice(currentUser))
                return model_Result<decimal>.Fail(AttemptGradeTeacherOnly);
            if (input == null || !input.AttemptId.HasValue || !TryParseGradeScore(input.Score, out decimal score))
                return model_Result<decimal>.Fail("Dữ liệu chấm điểm không hợp lệ.");

            int attemptId = input.AttemptId.Value;
            var scoped = await GradeableAttemptsAsync(attemptId, currentUser);
            if (scoped == null || !await scoped.AnyAsync())
                return model_Result<decimal>.Fail(AttemptGradeNotFound);

            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync();
                var attempt = await scoped.Include(a => a.Answers).FirstOrDefaultAsync();
                if (attempt == null)
                    return model_Result<decimal>.Fail(AttemptGradeNotFound);

                string error = ApplyAttemptGrade(attempt, score, input.TeacherFeedback, currentUser.UserId, _clock.LegacyLocalNow());
                if (error != null)
                    return model_Result<decimal>.Fail(error);

                await _db.SaveChangesAsync();
                transaction.Commit();
                return model_Result<decimal>.Success(attempt.TotalScore, "Đã lưu điểm và nhận xét bài kiểm tra.");
            }
        }

        /// <summary>
        /// Chốt các lượt thi đã hết giờ mà học sinh đóng trình duyệt (chưa ai nộp), trong phạm vi giáo viên/quản trị được xem.
        /// Giờ nộp ghi nhận là giờ hết hạn, rồi thu bài thực hành theo mốc đó.
        /// </summary>
        public Task<int> FinalizeExpiredAttemptsAsync(UserSessionModel currentUser)
        {
            return FinalizeExpiredAttemptsAsync(currentUser, CancellationToken.None);
        }

        internal Task<int> FinalizeExpiredAttemptsAsync(UserSessionModel currentUser, CancellationToken stopping)
        {
            return FinalizeExpiredAttemptsCoreAsync(currentUser, null, 50, stopping);
        }

        /// <summary>
        /// Chốt mọi lượt hết giờ của một đề (không giới hạn 50 lượt) trước khi xuất bảng điểm.
        /// </summary>
        public Task<int> FinalizeExpiredAttemptsForExamAsync(int examId, UserSessionModel currentUser)
        {
            return FinalizeExpiredAttemptsForExamAsync(examId, currentUser, CancellationToken.None);
        }

        internal Task<int> FinalizeExpiredAttemptsForExamAsync(int examId, UserSessionModel currentUser, CancellationToken stopping) =>
            FinalizeExpiredAttemptsCoreAsync(currentUser, examId, int.MaxValue, stopping);

        private async Task<int> FinalizeExpiredAttemptsCoreAsync(UserSessionModel currentUser, int? examId, int limit,
            CancellationToken stopping)
        {
            if (currentUser == null || (!currentUser.IsTeacher && !currentUser.IsAdmin))
                return 0;
            DateTime graceEnded = ExpirySweepCutoff(_clock.LegacyLocalNow());
            var scoped = await StaffReviewableAttemptsAsync(_db.ExamAttempts.AsNoTracking()
                .Where(a => a.Status == ExamAttemptStatus.Doing && a.ExpiresAt < graceEnded &&
                    (!examId.HasValue || a.ExamId == examId.Value)), currentUser);
            if (scoped == null)
                return 0;
            var ids = await scoped.OrderBy(a => a.ExpiresAt).Select(a => a.Id).Take(limit).ToListAsync(stopping);
            int finalized = 0;
            foreach (int id in ids)
            {
                stopping.ThrowIfCancellationRequested();
                try
                {
                    if (!await FinalizeExpiredAttemptAsync(id, stopping))
                        continue;
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // Transaction disposed without commit. Do not let accepted/tracked entities
                    // from that failed attempt bleed into a later SaveChanges on the scoped request.
                    foreach (var entry in _db.ChangeTracker.Entries().ToList())
                        entry.State = EntityState.Detached;
                    Trace.TraceWarning("Scoped expiry deferred: attemptId={0}; exception={1}", id, ex.GetType().Name);
                    continue;
                }
                finalized++;
            }
            return finalized;
        }

        internal static bool HasResolvedExpirySchool(ExamAttempt attempt)
        {
            int? schoolId = attempt?.Exam?.SchoolId;
            if (!schoolId.HasValue || attempt.Student == null || attempt.Student.Id != attempt.StudentId)
                return false;
            // Historical class snapshot is authoritative across a later student transfer; a legacy
            // attempt without one may be finalized only if the current school resolves consistently.
            return attempt.ClassId.HasValue
                ? attempt.SchoolClass != null && attempt.SchoolClass.Id == attempt.ClassId.Value && attempt.SchoolClass.SchoolId == schoolId.Value
                : attempt.Student.SchoolId == schoolId;
        }

        internal async Task<bool> FinalizeExpiredAttemptAsync(int attemptId, CancellationToken stopping = default)
        {
            if (QaIsolation.Enabled) return false;
            using (var transaction = _db.Database.BeginTransaction())
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync(stopping);
                var attempt = await _db.ExamAttempts.Include(a => a.Exam).Include(a => a.Student).Include(a => a.SchoolClass)
                    .FirstOrDefaultAsync(a => a.Id == attemptId, stopping);
                if (attempt == null || attempt.VoidedAtUtc.HasValue || !HasResolvedExpirySchool(attempt) ||
                    !CanSweepExpired(attempt, _clock.LegacyLocalNow()))
                    return false;
                await _db.Entry(attempt).Collection(a => a.Answers).LoadAsync(stopping);
                var examQuestions = await _db.ExamQuestions.Include(eq => eq.Question).AsNoTracking()
                    .Where(eq => eq.ExamId == attempt.ExamId).ToListAsync(stopping);
                bool queuedCapture = await GradeAndFinalizeAttemptInternalAsync(attempt, examQuestions, true, attempt.ExpiresAt);
                transaction.Commit();
                if (queuedCapture)
                    ExamPracticeCaptureWorker.Wake();
                return true;
            }
        }

        /// <summary>
        /// Chấm tay chỉ dành cho giáo viên (phạm vi lớp/môn kiểm tra riêng); quản trị trường/hệ thống chỉ xem bài và thống kê.
        /// </summary>
        internal const string SchoolAdminPracticeMessage =
            "Quản trị trường chỉ xem thống kê tổng hợp; bài làm và điểm thực hành chỉ học sinh và giáo viên phụ trách được xem.";

        /// <summary>
        /// Quản trị trường chỉ xem thống kê tổng hợp, không đọc bài làm hay điểm từng học sinh của đề có thực hành.
        /// </summary>
        internal static bool IsSchoolAdmin(UserSessionModel currentUser)
        {
            return currentUser != null && currentUser.IsAdmin && currentUser.SchoolId.HasValue;
        }

        internal static bool CanGradePractice(UserSessionModel currentUser)
        {
            return currentUser != null && currentUser.IsTeacher && currentUser.SchoolId.HasValue;
        }

        private static readonly ExamAttemptStatus[] CanReviewStatuses =
            { ExamAttemptStatus.Submitted, ExamAttemptStatus.TimeoutSubmitted };

        internal static bool TryParseGradeScore(string raw, out decimal score)
        {
            return decimal.TryParse(raw?.Trim().Replace(',', '.'),
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out score);
        }

        private static decimal? GetAttemptMaxScore(ExamAttempt attempt)
        {
            return SumMaxScores(attempt.Answers.Select(a => a.MaxScoreAtStart));
        }

        private static decimal? SumMaxScores(IEnumerable<decimal?> scores) => ExamReceiptPolicy.SumKnownMaximum(scores);

        internal static string AttemptGradeBlockReason(bool hasPendingGrade, decimal? maxScore)
        {
            if (hasPendingGrade)
                return "Hãy chấm các câu thực hành trước khi lưu điểm toàn bài.";
            return maxScore.HasValue ? null : "Không xác định được điểm tối đa của lượt thi.";
        }

        internal static decimal? CapAttemptGradeMax(decimal? maxScore)
        {
            return maxScore.HasValue ? Math.Min(maxScore.Value, 999.999m) : (decimal?)null;
        }

        internal static string ApplyAttemptGrade(ExamAttempt attempt, decimal score, string feedback, int graderId, DateTime now)
        {
            if (attempt.VoidedAtUtc.HasValue)
                return AttemptVoided;
            if (!CanReviewAttempt(attempt.Status))
                return "Chỉ chấm điểm lượt thi đã nộp.";

            decimal? maxScore = GetAttemptMaxScore(attempt);
            string blockReason = AttemptGradeBlockReason(attempt.Answers.Any(ExamPracticeRules.IsPendingManualGrade), maxScore);
            if (blockReason != null)
                return blockReason;
            if (score < 0m || score > CapAttemptGradeMax(maxScore) || Math.Round(score, 3) != score)
                return "Điểm phải nằm trong thang điểm của lượt thi và có tối đa ba chữ số thập phân.";

            string cleanFeedback = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
            if (cleanFeedback != null && cleanFeedback.Length > 1000)
                return "Nhận xét không vượt quá 1000 ký tự.";

            attempt.TotalScore = score;
            attempt.TeacherFeedback = cleanFeedback;
            attempt.TeacherGradedByUserId = graderId;
            attempt.TeacherGradedAt = now;
            return null;
        }

        internal static void ApplyManualGrade(ExamAttempt attempt, ExamAttemptAnswer answer, decimal score, string feedback,
            int graderId, DateTime now)
        {
            answer.EarnedScore = score;
            answer.IsCorrect = answer.MaxScoreAtStart.HasValue && score == answer.MaxScoreAtStart.Value;
            answer.TeacherFeedback = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
            answer.ManualGradedAt = now;
            answer.ManualGradedByUserId = graderId;
            if (!attempt.TeacherGradedAt.HasValue)
                attempt.TotalScore = ExamPracticeRules.TotalScore(attempt.Answers);
        }

        internal static string TryApplyPracticeGrade(ExamAttempt attempt, ExamAttemptAnswer answer, ExamPracticeArtifactSummary artifact,
            PracticeGradeInputModel input, int graderId, DateTime now)
        {
            if (attempt.VoidedAtUtc.HasValue)
                return AttemptVoided;
            string error = ExamPracticeRules.ValidatePracticeGrade(answer, artifact, input.Score);
            if (error == null)
                ApplyManualGrade(attempt, answer, input.Score, input.TeacherFeedback, graderId, now);
            return error;
        }

        #region --- Các hàm xử lý nội bộ ---

        private async Task<ExamAttempt> LockStudentAttemptAsync(int attemptId, UserSessionModel student)
        {
            if (!student.IsStudent)
            {
                return null;
            }

            // Keep the attempt locked until the answer write or final grading commits.
            var id = await LockStudentAttemptIdAsync(_db, attemptId, student.UserId);
            if (!id.HasValue)
            {
                return null;
            }

            return await _db.ExamAttempts.Include(a => a.Exam).FirstOrDefaultAsync(a => a.Id == id &&
                (a.Exam.SchoolId == null || a.Exam.SchoolId == student.SchoolId));
        }

        internal static Task<int?> LockStudentAttemptIdAsync(ItExamDbContext db, int attemptId, int studentId)
        {
            return db.Database.SqlQuery<int?>(
                "SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0 AND StudentId = @p1",
                attemptId, studentId).SingleOrDefaultAsync();
        }

        internal static ExamAttemptResultViewModel BuildReceiptOnly(ExamAttempt attempt, bool allowStudentViewResult) =>
            ExamReceiptPolicy.BuildReceiptOnly(attempt, allowStudentViewResult);

        internal static IQueryable<ExamAttempt> StudentFinalizedAttempts(IQueryable<ExamAttempt> attempts, UserSessionModel student)
        {
            return OfficialSubmissions(attempts).Where(a => a.StudentId == student.UserId);
        }

        internal static IQueryable<ExamAttempt> CountedAttempts(IQueryable<ExamAttempt> attempts)
        {
            return attempts.Where(a => !a.VoidedAtUtc.HasValue && a.Status != ExamAttemptStatus.Doing);
        }

        internal static IQueryable<ExamAttempt> OfficialSubmissions(IQueryable<ExamAttempt> attempts)
        {
            return attempts.Where(a => !a.VoidedAtUtc.HasValue &&
                (a.Status == ExamAttemptStatus.Submitted || a.Status == ExamAttemptStatus.TimeoutSubmitted));
        }

        internal static string AnswerVersion(ExamAttemptAnswer answer) =>
            answer.AnswerRevision.ToString(CultureInfo.InvariantCulture);

        private static bool ValidAnswerRevision(long? revision) =>
            revision.HasValue && revision.Value >= 0 && revision.Value < long.MaxValue;

        internal static bool ValidFinalAnswerBatch(IList<SaveAnswerInputModel> answers)
        {
            if (answers == null) return true;
            if (answers.Count > QuestionJson.MaxBatchAnswers) return false;
            int total = 0;
            var seen = new HashSet<int>();
            foreach (var answer in answers)
            {
                if (answer?.QuestionId == null || answer.QuestionId.Value <= 0 ||
                    !answer.AttemptId.HasValue || answer.AttemptId.Value <= 0 || !seen.Add(answer.QuestionId.Value) ||
                    !QuestionJson.TryReadStudentAnswer(answer.StudentAnswerJson, out _))
                    return false;
                total += answer.StudentAnswerJson.Length;
                if (total > QuestionJson.MaxBatchCharacters) return false;
            }
            return true;
        }

        internal static bool FinalAnswerMatchesQuestion(ExamAttemptAnswer answer, SaveAnswerInputModel input,
            IDictionary<int, QuestionType> liveTypes)
        {
            if (answer == null || input == null) return false;
            var type = answer.QuestionTypeAtStart;
            if (!type.HasValue && liveTypes.TryGetValue(answer.QuestionId, out var current)) type = current;
            return type.HasValue && QuestionJson.ValidStudentAnswerFor(input.StudentAnswerJson, type.Value);
        }

        // Called only while submission owns the same attempt lock as autosave.
        // A newer DB answer is never replaced just because a client submits a stale draft.
        internal static bool TryApplyFinalAnswer(ExamAttemptAnswer answer, SaveAnswerInputModel input, DateTime now)
        {
            if (answer == null || input == null || !ValidAnswerRevision(input.ExpectedAnswerRevision))
                return false;

            long expected = input.ExpectedAnswerRevision.Value;
            if (answer.AnswerRevision == expected + 1 &&
                string.Equals(answer.StudentAnswerJson, input.StudentAnswerJson, StringComparison.Ordinal))
                return true; // exact autosave already committed; lost ACK

            if (answer.AnswerRevision != expected)
                return false;

            if (answer.AnswerRevision == long.MaxValue)
                return false;

            answer.StudentAnswerJson = input.StudentAnswerJson;
            answer.AnswerRevision++;
            answer.UpdatedAt = now;
            return true;
        }

        // The caller must already have authorized the attempt. These SQL predicates
        // also reject inconsistent legacy artifact ownership; never read a wrong-owner
        // CloudFileId, document link or stored content into a result DTO.
        internal static IQueryable<ExamPracticeArtifact> MatchingArtifactOwners(IQueryable<ExamPracticeArtifact> artifacts) =>
            artifacts.Where(a => a.Attempt.Exam.SchoolId.HasValue &&
                a.SchoolId == a.Attempt.Exam.SchoolId.Value && a.StudentId == a.Attempt.StudentId);

        internal static IQueryable<ExamPracticeArtifact> MismatchedArtifactOwners(IQueryable<ExamPracticeArtifact> artifacts) =>
            artifacts.Where(a => !a.Attempt.Exam.SchoolId.HasValue ||
                a.SchoolId != a.Attempt.Exam.SchoolId.Value || a.StudentId != a.Attempt.StudentId);

        internal static ExamPracticeArtifactSummary BlockedArtifactScope(int questionId) =>
            new ExamPracticeArtifactSummary
            {
                QuestionId = questionId,
                ScopeMismatch = true,
                CaptureError = "Chưa thể xác minh phạm vi bài làm. Vui lòng liên hệ quản trị viên."
            };

        private async Task<List<ExamPracticeArtifactSummary>> ArtifactSummariesAsync(int attemptId, int? questionId = null)
        {
            var artifacts = _db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.AttemptId == attemptId);
            if (questionId.HasValue)
                artifacts = artifacts.Where(a => a.QuestionId == questionId.Value);
            var matching = await MatchingArtifactOwners(artifacts).Select(ArtifactSummary).ToListAsync();
            var summaries = matching.ToDictionary(a => a.QuestionId);
            // Load only question keys for mismatches. A blocked placeholder cannot be
            // mistaken for "no artifact" (which may legitimately allow manual grading).
            foreach (int invalidQuestionId in await MismatchedArtifactOwners(artifacts).Select(a => a.QuestionId).ToListAsync())
                summaries[invalidQuestionId] = BlockedArtifactScope(invalidQuestionId);
            return summaries.Values.ToList();
        }

        internal static readonly System.Linq.Expressions.Expression<Func<ExamPracticeArtifact, ExamPracticeArtifactSummary>> ArtifactSummary =
            a => new ExamPracticeArtifactSummary
            {
                QuestionId = a.QuestionId,
                AppType = a.AppType,
                CloudFileId = a.CloudFileId,
                HasDriveFile = a.CloudFileId != null,
                HasPrivateDriveFile = a.CloudFileId != null && a.PermissionId != null &&
                    a.PermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix),
                HasContent = a.Content != null || a.DrawingFileId != null,
                ContentType = a.ContentType,
                CapturedAt = a.CapturedAt,
                DriveLockedAt = a.DriveLockedAt,
                DriveVerifiedAtUtc = a.DriveVerifiedAtUtc,
                SubmittedViewerVerifiedAtUtc = a.SubmittedViewerVerifiedAtUtc,
                SubmittedViewerError = a.SubmittedViewerError,
                CaptureError = a.CaptureError == null || a.CaptureError == "" ? a.CaptureError :
                    (a.CaptureError.StartsWith("Tệp bị sửa lúc ") || a.CaptureError.StartsWith("Tệp có chỉnh sửa của "))
                        ? SafeErrors.LateCaptureNotice : SafeErrors.CaptureFailureNotice
            };

        /// <summary>
        /// Chỉ chốt hộ khi đã qua cả thời gian ân hạn mạng, để bài nộp đúng giờ còn đang gửi không bị bỏ đáp án.
        /// </summary>
        internal static bool CanSweepExpired(ExamAttempt attempt, DateTime now) =>
            ExamExpiryPolicy.CanSweepExpired(attempt, now);

        internal static DateTime ExpirySweepCutoff(DateTime now) => ExamExpiryPolicy.ExpirySweepCutoff(now);

        internal static bool AcceptsAnswers(ExamAttempt attempt, DateTime now) =>
            ExamExpiryPolicy.AcceptsAnswers(attempt, now);

        internal static bool HasExpired(ExamAttempt attempt, DateTime now) =>
            ExamExpiryPolicy.HasExpired(attempt, now);

        internal static int RemainingSeconds(DateTime expiresAt, DateTime now) =>
            ExamExpiryPolicy.RemainingSeconds(expiresAt, now);

        internal static bool CanReviewAttempt(ExamAttemptStatus status)
        {
            return status == ExamAttemptStatus.Submitted || status == ExamAttemptStatus.TimeoutSubmitted;
        }

        private sealed class AttemptResultRow
        {
            public ExamAttemptResultViewModel Result { get; set; }
            public bool AllowStudentViewResult { get; set; }
            public int? ClassSchoolId { get; set; }
            public IEnumerable<ResultAnswerRow> Answers { get; set; }
        }

        private sealed class ResultAnswerRow
        {
            public int Id { get; set; }
            public int? SchoolId { get; set; }
            public bool HasQuestion { get; set; }
            public ExamQuestionReviewViewModel Review { get; set; }
        }

        private static readonly Expression<Func<ExamAttempt, AttemptResultRow>> AttemptResultProjection = ResultProjection(allowLiveQuestion: true);
        private static readonly Expression<Func<ExamAttempt, AttemptResultRow>> StudentAttemptResultProjection = ResultProjection(allowLiveQuestion: false);

        private static Expression<Func<ExamAttempt, AttemptResultRow>> ResultProjection(bool allowLiveQuestion) => attempt =>
            new AttemptResultRow
            {
                AllowStudentViewResult = attempt.Exam != null && attempt.Exam.AllowStudentViewResult,
                ClassSchoolId = attempt.Student == null || attempt.Student.SchoolClass == null
                    ? (int?)null : attempt.Student.SchoolClass.SchoolId,
                Result = new ExamAttemptResultViewModel
                {
                    AttemptId = attempt.Id,
                    ExamId = attempt.ExamId,
                    ClassId = attempt.ClassId ?? (attempt.Student == null ? (int?)null : attempt.Student.ClassId),
                    ExamTitle = attempt.Exam == null ? null : attempt.Exam.Title,
                    StudentFullName = attempt.Student == null ? null : attempt.Student.FullName,
                    ClassName = attempt.Student == null || attempt.Student.SchoolClass == null
                        ? null : attempt.Student.SchoolClass.ClassName,
                    AttemptNumber = attempt.AttemptNumber,
                    StartTime = attempt.StartTime,
                    SubmittedAt = attempt.SubmitTime,
                    TotalScore = attempt.TotalScore,
                    Status = attempt.Status,
                    FocusMonitoringEnabled = attempt.FocusMonitoringEnabled,
                    TeacherFeedback = attempt.TeacherFeedback,
                    TeacherGradedAt = attempt.TeacherGradedAt,
                    VoidedAtUtc = attempt.VoidedAtUtc,
                    VoidReason = attempt.VoidReason
                },
                Answers = from ans in attempt.Answers
                          let pinned = ans.QuestionTypeAtStart.HasValue
                          let questionType = pinned ? ans.QuestionTypeAtStart.Value
                              : !allowLiveQuestion || ans.Question == null ? default(QuestionType) : ans.Question.QuestionType
                          select new ResultAnswerRow
                          {
                              Id = ans.Id,
                              SchoolId = ans.Question == null ? null : ans.Question.SchoolId,
                              HasQuestion = !allowLiveQuestion || pinned || ans.Question != null,
                              Review = new ExamQuestionReviewViewModel
                              {
                                  QuestionId = ans.QuestionId,
                                  QuestionType = questionType,
                                  HistoricalContentUnavailable = !allowLiveQuestion && !pinned,
                                  ContentHtml = pinned ? ans.ContentHtmlAtStart : !allowLiveQuestion || ans.Question == null ? null : ans.Question.ContentHtml,
                                  OptionsJson = questionType == QuestionType.CloudPractice ? null
                                      : pinned ? ans.OptionsJsonAtStart : !allowLiveQuestion || ans.Question == null ? null : ans.Question.OptionsJson,
                                  AnswerKeyJson = questionType == QuestionType.CloudPractice ? null
                                      : pinned ? ans.AnswerKeyJsonAtStart : !allowLiveQuestion || ans.Question == null ? null : ans.Question.AnswerKeyJson,
                                  StudentAnswerJson = ans.StudentAnswerJson,
                                  IsCorrect = ans.IsCorrect,
                                  EarnedScore = ans.EarnedScore,
                                  MaxScore = ans.MaxScoreAtStart,
                                  ExplanationHtml = pinned ? ans.ExplanationHtmlAtStart
                                      : !allowLiveQuestion || ans.Question == null ? null : ans.Question.ExplanationHtml,
                                  RequiresManualGrading = ans.RequiresManualGrading,
                                  IsManuallyGraded = ans.ManualGradedAt.HasValue,
                                  TeacherFeedback = ans.TeacherFeedback
                              }
                          }
            };

        private static readonly Func<ExamAttempt, AttemptResultRow> ProjectAttemptResult = AttemptResultProjection.Compile();
        private static readonly Func<ExamAttempt, AttemptResultRow> ProjectStudentAttemptResult = StudentAttemptResultProjection.Compile();

        internal static ExamAttemptResultViewModel BuildAttemptResult(ExamAttempt attempt, UserSessionModel currentUser = null,
            IList<ExamPracticeArtifactSummary> artifacts = null) =>
            BuildAttemptResult(currentUser != null && currentUser.IsStudent
                ? ProjectStudentAttemptResult(attempt) : ProjectAttemptResult(attempt), currentUser, artifacts);

        private static ExamAttemptResultViewModel BuildAttemptResult(AttemptResultRow attempt, UserSessionModel currentUser,
            IList<ExamPracticeArtifactSummary> artifacts)
        {
            if (currentUser != null && currentUser.IsStudent && !attempt.AllowStudentViewResult)
                return BuildReceiptOnly(new ExamAttempt
                {
                    Id = attempt.Result.AttemptId,
                    SubmitTime = attempt.Result.SubmittedAt,
                    Status = attempt.Result.Status
                }, false);
            var artifactLookup = (artifacts ?? new List<ExamPracticeArtifactSummary>()).ToDictionary(a => a.QuestionId);
            var answers = attempt.Answers
                .Where(a => AccessScopeService.CanSchoolAdminReadMaterial(currentUser, a.SchoolId))
                .OrderBy(a => a.Id)
                .ToList();
            var result = attempt.Result;
            if (!AccessScopeService.CanSchoolAdminReadMaterial(currentUser, attempt.ClassSchoolId))
                result.ClassName = null;
            result.TotalQuestions = answers.Count;
            result.MaxPossibleScore = SumMaxScores(attempt.Answers.Select(a => a.Review.MaxScore));

            int order = 1;
            foreach (var answer in answers.Where(a => a.HasQuestion))
            {
                var review = answer.Review;
                // Only released/authorized review rows reach here. The answer key has its own
                // explicit policy; stray teacher metadata must never travel in display options.
                if (review.OptionsJson != null)
                    review.OptionsJson = QuestionJson.ProjectDisplayOptionsJson(review.QuestionType, review.OptionsJson);
                review.DisplayOrder = order++;
                review.Artifact = artifactLookup.TryGetValue(review.QuestionId, out var artifact) ? artifact : null;
                result.QuestionReviews.Add(review);
            }

            var reviews = answers.Select(a => a.Review);
            var pending = reviews.Where(r => r.IsPendingManualGrade).ToList();
            result.PendingManualCount = pending.Count;
            result.PendingManualMaxScore = pending.Sum(r => r.MaxScore ?? 0m);
            result.FullyCorrectCount = reviews.Count(r => r.IsCorrect && !r.RequiresManualGrading);
            return result;
        }

        /// <summary>
        /// Chấm các lượt đã hết giờ nhưng học sinh bỏ dở có chứa câu hỏi này, theo phiên bản câu đã chốt của lượt (lượt cũ: đáp án hiện tại).
        /// Giống lượt quét hết giờ: chờ hết thời gian ân hạn, giờ nộp là giờ hết hạn, câu thực hành giữ trạng thái chờ chấm.
        /// Trả về các lượt đã chốt để thu bài thực hành sau khi giao dịch hoàn tất.
        /// </summary>
        internal async Task<bool> FinalizeAbandonedAttemptsAsync(int questionId, DateTime now)
        {
            DateTime cutoff = now.AddSeconds(-NetworkGracePeriodSeconds);
            var abandoned = await _db.ExamAttempts.AsNoTracking()
                .Where(a => a.Status == ExamAttemptStatus.Doing && a.ExpiresAt < cutoff &&
                    a.Answers.Any(ans => ans.QuestionId == questionId))
                .OrderBy(a => a.Id).Select(a => a.Id)
                .ToListAsync();

            bool queuedCapture = false;
            foreach (int attemptId in abandoned)
            {
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                    .ToListAsync();
                var attempt = await _db.ExamAttempts.Include(a => a.Answers).Include(a => a.Exam)
                    .Include(a => a.Student).Include(a => a.SchoolClass).FirstOrDefaultAsync(a => a.Id == attemptId);
                // The teacher ordering-edit convenience sweep is part of the caller's
                // transaction; enforce the same provenance/void guard as the independent
                // worker. The caller's existing Doing-attempt blocker preserves holds.
                if (attempt == null || attempt.VoidedAtUtc.HasValue || !HasResolvedExpirySchool(attempt) ||
                    !CanSweepExpired(attempt, now))
                    continue;
                var examQuestions = await _db.ExamQuestions
                    .Include(eq => eq.Question)
                    .AsNoTracking()
                    .Where(eq => eq.ExamId == attempt.ExamId)
                    .ToListAsync();
                queuedCapture |= await GradeAndFinalizeAttemptInternalAsync(attempt, examQuestions, true, attempt.ExpiresAt);
            }
            return queuedCapture;
        }

        internal const string InvalidStoredKeyMessage =
            "Dữ liệu đáp án hoặc thang điểm gốc của đề cần giáo viên kiểm tra. Hệ thống không tự chấm sai; bản nháp đã lưu vẫn được giữ.";

        internal const string AmbiguousStoredAnswerMessage =
            "Bản nháp đã lưu có định dạng cũ cần giáo viên kiểm tra. Hệ thống giữ nguyên bản gốc; nếu còn thời gian, hãy chọn và lưu lại đáp án.";

        internal sealed class InvalidQuestionGradeException : Exception
        {
            internal InvalidQuestionGradeException(int questionId, bool ambiguousAnswer = false)
                : base(ambiguousAnswer ? AmbiguousStoredAnswerMessage : InvalidStoredKeyMessage)
            {
                Trace.TraceWarning(ambiguousAnswer
                    ? "Exam grading blocked: ambiguous historical answer for question {0}."
                    : "Exam grading blocked: invalid stored key, question link or score for question {0}.", questionId);
            }
        }

        private static void EnsureGradableAnswers(ExamAttempt attempt, IList<ExamQuestion> examQuestions, ISet<int> practiceAnswerIds)
        {
            var lookup = examQuestions.ToDictionary(eq => eq.QuestionId);
            foreach (var answer in attempt.Answers)
            {
                // Read only pinned columns, not the lazy Question navigation property. A live link
                // is required only for legacy type/max fallback. Never fabricate a zero maximum.
                lookup.TryGetValue(answer.QuestionId, out var current);
                QuestionType gradeType;
                if (answer.QuestionTypeAtStart.HasValue)
                {
                    gradeType = answer.QuestionTypeAtStart.Value;
                    if (!QuestionJson.KeyMatchesOptions(gradeType, answer.OptionsJsonAtStart, answer.AnswerKeyJsonAtStart) ||
                        (answer.QuestionTypeAtStart.Value != QuestionType.CloudPractice &&
                         (!answer.MaxScoreAtStart.HasValue && current == null)))
                        throw new InvalidQuestionGradeException(answer.QuestionId);
                }
                else if (current?.Question != null)
                {
                    gradeType = current.Question.QuestionType;
                    if (!QuestionJson.KeyMatchesOptions(gradeType, current.Question.OptionsJson, current.Question.AnswerKeyJson))
                        throw new InvalidQuestionGradeException(answer.QuestionId);
                }
                else if (!practiceAnswerIds.Contains(answer.QuestionId))
                {
                    // Existing manual-practice fallback is preserved. An unpinned ordinary/unknown
                    // answer with no current exam link is not safely gradeable.
                    throw new InvalidQuestionGradeException(answer.QuestionId);
                }
                else gradeType = QuestionType.CloudPractice;
                if (QuestionJson.ReadStoredAnswer(answer.StudentAnswerJson, gradeType, out _) == QuestionJson.StoredAnswerKind.Ambiguous)
                    throw new InvalidQuestionGradeException(answer.QuestionId, ambiguousAnswer: true);
            }
        }

        private async Task<HashSet<int>> CurrentPracticeAnswerIdsAsync(ExamAttempt attempt)
        {
            var answerIds = attempt.Answers.Select(a => a.QuestionId).ToList();
            return new HashSet<int>(await _db.Questions.AsNoTracking()
                .Where(q => answerIds.Contains(q.Id) && q.QuestionType == QuestionType.CloudPractice)
                .Select(q => q.Id).ToListAsync());
        }

        private async Task<bool> GradeAndFinalizeAttemptInternalAsync(
            ExamAttempt attempt,
            IList<ExamQuestion> examQuestions,
            bool isTimeout,
            DateTime submittedAt, HashSet<int> checkedPracticeIds = null)
        {
            // Submit already validated all questions before applying final answers. Sweeps perform
            // the same preflight before changing any tracked grades. Use the existing live-practice
            // read exactly once, even for the fully pinned ordinary fast path.
            var practiceAnswerIds = checkedPracticeIds ?? await CurrentPracticeAnswerIdsAsync(attempt);
            if (checkedPracticeIds == null) EnsureGradableAnswers(attempt, examQuestions, practiceAnswerIds);
            var questionLookup = examQuestions.ToDictionary(eq => eq.QuestionId, eq => eq);
            decimal totalEarned = 0m;

            foreach (var studentAns in attempt.Answers)
            {
                questionLookup.TryGetValue(studentAns.QuestionId, out ExamQuestion eq);
                totalEarned += GradeAnswer(studentAns, eq, practiceAnswerIds.Contains(studentAns.QuestionId), _questionStrategyFactory, keyChecked: true);
            }

            attempt.TotalScore = totalEarned;
            attempt.SubmitTime = submittedAt;
            attempt.Status = isTimeout ? ExamAttemptStatus.TimeoutSubmitted : ExamAttemptStatus.Submitted;

            bool queuedCapture = false;
            if (practiceAnswerIds.Count != 0 || attempt.Answers.Any(a => a.RequiresManualGrading))
            {
                var artifacts = await _db.ExamPracticeArtifacts.Where(a => a.AttemptId == attempt.Id &&
                        (a.AppType == WorkspaceAppType.DrawIO ? a.DrawingFileId != null : a.CloudFileId != null))
                    .OrderBy(a => a.Id).ToListAsync();
                foreach (var artifact in artifacts)
                    queuedCapture |= await ExamPracticeCaptureOutbox.EnqueueAsync(_db, artifact, submittedAt,
                        attempt.ExpiresAt, capture: true);
            }
            await _db.SaveChangesAsync();
            return queuedCapture;
        }

        /// <summary>
        /// Tạo bản ghi trả lời và chốt phiên bản câu hỏi (nội dung, phương án, đáp án, quy tắc điểm) tại lúc bắt đầu lượt thi.
        /// </summary>
        internal static ExamAttemptAnswer NewPinnedAnswer(int attemptId, ExamQuestion eq, DateTime now)
        {
            Question question = eq.Question;
            return new ExamAttemptAnswer
            {
                AttemptId = attemptId,
                QuestionId = eq.QuestionId,
                StudentAnswerJson = null,
                IsCorrect = false,
                EarnedScore = 0m,
                MaxScoreAtStart = eq.Score,
                QuestionTypeAtStart = question.QuestionType,
                ScoringRuleAtStart = question.ScoringRule,
                ContentHtmlAtStart = question.ContentHtml,
                OptionsJsonAtStart = question.OptionsJson,
                AnswerKeyJsonAtStart = question.AnswerKeyJson,
                ExplanationHtmlAtStart = question.ExplanationHtml,
                UpdatedAt = now
            };
        }

        internal static void RefreshPracticeQuestionSnapshots(IEnumerable<ExamQuestion> selectedQuestions,
            IReadOnlyDictionary<int, Question> latestQuestions)
        {
            foreach (var selected in selectedQuestions)
            {
                if (latestQuestions.TryGetValue(selected.QuestionId, out var latest))
                    selected.Question = latest;
            }
        }

        internal static bool HasPinnedQuestion(ExamAttemptAnswer answer)
        {
            return answer != null && answer.QuestionTypeAtStart.HasValue;
        }

        internal static bool HasCompletePinnedPaper(ICollection<ExamAttemptAnswer> answers)
        {
            return answers != null && answers.Count > 0 && answers.All(answer =>
                HasPinnedQuestion(answer) && answer.MaxScoreAtStart.HasValue &&
                answer.ScoringRuleAtStart.HasValue &&
                Enum.IsDefined(typeof(QuestionType), answer.QuestionTypeAtStart.Value) &&
                Enum.IsDefined(typeof(QuestionScoringRule), answer.ScoringRuleAtStart.Value) &&
                !string.IsNullOrWhiteSpace(answer.ContentHtmlAtStart) &&
                (answer.QuestionTypeAtStart.Value == QuestionType.CloudPractice
                    ? QuestionJson.ValidPracticeKey(answer.AnswerKeyJsonAtStart) &&
                      QuestionJson.ValidAuthoringOptions(QuestionType.CloudPractice, answer.OptionsJsonAtStart) &&
                      CloudPracticeQuestionHelper.TryReadOptions(answer.OptionsJsonAtStart, out _)
                    : QuestionJson.KeyMatchesOptions(answer.QuestionTypeAtStart.Value,
                        answer.OptionsJsonAtStart, answer.AnswerKeyJsonAtStart)));
        }

        internal static bool CanGradeOrdinarySubmissionFromPinnedAnswers(ICollection<ExamAttemptAnswer> answers)
        {
            return answers != null && answers.Count > 0 &&
                answers.All(answer => HasPinnedQuestion(answer) && answer.MaxScoreAtStart.HasValue &&
                    answer.QuestionTypeAtStart.Value != QuestionType.CloudPractice &&
                    Enum.IsDefined(typeof(QuestionType), answer.QuestionTypeAtStart.Value));
        }


        /// <summary>
        /// Câu hỏi theo phiên bản đã chốt của lượt thi; lượt cũ chưa chốt dùng câu hiện hành (có thể null).
        /// </summary>
        internal static Question PinnedQuestion(ExamAttemptAnswer answer, Question current = null)
        {
            current = current ?? answer?.Question;
            if (!HasPinnedQuestion(answer))
                return current;

            return new Question
            {
                Id = answer.QuestionId,
                QuestionType = answer.QuestionTypeAtStart.Value,
                ScoringRule = answer.ScoringRuleAtStart ?? QuestionScoringRule.AllOrNothing,
                ContentHtml = answer.ContentHtmlAtStart,
                OptionsJson = answer.OptionsJsonAtStart,
                AnswerKeyJson = answer.AnswerKeyJsonAtStart,
                ExplanationHtml = answer.ExplanationHtmlAtStart,
                Grade = current?.Grade ?? default(GradeLevel),
                Difficulty = current?.Difficulty ?? QuestionDifficulty.Medium,
                IsActive = current?.IsActive ?? true,
                CreatedByUserId = current?.CreatedByUserId ?? 0,
                CreatedAt = current?.CreatedAt ?? default(DateTime),
                UpdatedAt = current?.UpdatedAt
            };
        }

        /// <summary>
        /// Chấm một câu theo phiên bản đã chốt; lượt cũ chưa chốt chấm theo câu đang nằm trong đề như trước.
        /// </summary>
        internal static decimal GradeAnswer(ExamAttemptAnswer studentAns, ExamQuestion currentExamQuestion, bool isPracticeQuestion,
            IQuestionStrategyFactory strategyFactory, bool keyChecked = false)
        {
            Question question;
            decimal maxScore;
            if (HasPinnedQuestion(studentAns))
            {
                question = PinnedQuestion(studentAns);
                if (question.QuestionType != QuestionType.CloudPractice && !studentAns.MaxScoreAtStart.HasValue && currentExamQuestion == null)
                    throw new InvalidQuestionGradeException(studentAns.QuestionId);
                maxScore = studentAns.MaxScoreAtStart ?? currentExamQuestion?.Score ?? 0m;
            }
            else if (currentExamQuestion?.Question != null)
            {
                question = currentExamQuestion.Question;
                maxScore = studentAns.MaxScoreAtStart ?? Math.Max(studentAns.EarnedScore, currentExamQuestion.Score);
            }
            else
            {
                if (!isPracticeQuestion)
                    throw new InvalidQuestionGradeException(studentAns.QuestionId);
                studentAns.RequiresManualGrading = true;
                studentAns.IsCorrect = false;
                studentAns.EarnedScore = 0m;
                return 0m;
            }

            if (!keyChecked && !QuestionJson.KeyMatchesOptions(question.QuestionType, question.OptionsJson, question.AnswerKeyJson))
                throw new InvalidQuestionGradeException(studentAns.QuestionId);
            if (QuestionJson.ReadStoredAnswer(studentAns.StudentAnswerJson, question.QuestionType, out string safeAnswer) == QuestionJson.StoredAnswerKind.Ambiguous)
                throw new InvalidQuestionGradeException(studentAns.QuestionId, ambiguousAnswer: true);
            IQuestionStrategy strategy = strategyFactory.GetStrategy(question.QuestionType);
            // Use an in-memory compatibility value only; never overwrite the acknowledged raw JSON.
            var gradeOutcome = strategy.Grade(question.AnswerKeyJson, safeAnswer, maxScore, question.ScoringRule);

            if (gradeOutcome.IsSuccess && gradeOutcome.Data != null)
            {
                studentAns.RequiresManualGrading = gradeOutcome.Data.RequiresManualGrading;
                studentAns.IsCorrect = gradeOutcome.Data.IsFullCorrect;
                studentAns.EarnedScore = gradeOutcome.Data.EarnedScore;
                return gradeOutcome.Data.EarnedScore;
            }

            // A failed grading strategy is a key/system issue, not a wrong answer.
            throw new InvalidQuestionGradeException(studentAns.QuestionId);
        }

        internal static ExamPaperViewModel BuildExamPaperViewModel(
            Exam exam,
            ExamAttempt attempt,
            IList<ExamQuestion> examQuestions,
            IQuestionStrategyFactory strategyFactory, DateTime? currentTime = null)
        {
            var questionLookup = examQuestions.ToDictionary(eq => eq.QuestionId, eq => eq);

            var paper = new ExamPaperViewModel
            {
                AttemptId = attempt.Id,
                StudentId = attempt.StudentId,
                ExamId = exam.Id,
                ExamTitle = exam.Title,
                AttemptNumber = attempt.AttemptNumber,
                DurationMinutes = exam.DurationMinutes,
                StartTime = attempt.StartTime,
                ExpiresAt = attempt.ExpiresAt,
                RemainingSeconds = RemainingSeconds(attempt.ExpiresAt, (currentTime ?? SystemClock.Instance.LegacyLocalNow())),
                FocusMonitoringEnabled = attempt.FocusMonitoringEnabled
            };

            int displayIndex = 1;
            foreach (var ansRecord in attempt.Answers.OrderBy(a => a.Id))
            {
                Question question;
                if (HasPinnedQuestion(ansRecord))
                {
                    question = PinnedQuestion(ansRecord);
                }
                else if (questionLookup.TryGetValue(ansRecord.QuestionId, out ExamQuestion eq) && eq.Question != null)
                {
                    question = eq.Question;
                }
                else
                {
                    continue;
                }

                IQuestionStrategy strategy = strategyFactory.GetStrategy(question.QuestionType);
                string clientOptionsJson = strategy.BuildClientOptionsJson(question.OptionsJson, exam.ShuffleOptions);

                paper.Questions.Add(new ExamQuestionClientViewModel
                {
                    QuestionId = ansRecord.QuestionId,
                    DisplayOrder = displayIndex++,
                    QuestionType = question.QuestionType,
                    MaxScore = ansRecord.MaxScoreAtStart,
                    ContentHtml = question.ContentHtml,
                    ClientOptionsJson = clientOptionsJson,
                    SavedStudentAnswerJson = ansRecord.StudentAnswerJson,
                    SavedAnswerVersion = AnswerVersion(ansRecord),
                    IsFlagged = ansRecord.IsFlagged
                });
            }

            return paper;
        }

        internal static bool CanTeacherPreviewExam(
            UserSessionModel currentUser,
            int? examSchoolId,
            int examSubjectId,
            IAccessScopeService accessScope)
        {
            if (currentUser == null || !currentUser.IsTeacher || accessScope == null)
                return false;

            return AccessScopeService.CanAccessExamSchool(currentUser, examSchoolId) &&
                   accessScope.CanAccessTeachingMaterial(currentUser, examSchoolId, examSubjectId);
        }

        internal static ExamPaperViewModel BuildPreviewExamPaperViewModel(
            Exam exam,
            IList<ExamQuestion> selectedQuestions,
            IQuestionStrategyFactory strategyFactory, DateTime? currentTime = null)
        {
            DateTime now = currentTime ?? SystemClock.Instance.LegacyLocalNow();
            var paper = new ExamPaperViewModel
            {
                AttemptId = 0,
                StudentId = 0,
                IsFinalized = false,
                IsPreviewMode = true,
                PreviewIsPublished = exam.IsPublished,
                ExamId = exam.Id,
                ExamTitle = exam.Title,
                AttemptNumber = 0,
                DurationMinutes = exam.DurationMinutes,
                StartTime = now,
                ExpiresAt = now.AddMinutes(exam.DurationMinutes),
                RemainingSeconds = Math.Max(0, exam.DurationMinutes * 60)
            };

            int displayIndex = 1;
            foreach (var eq in selectedQuestions)
            {
                if (eq == null || eq.Question == null) continue;
                IQuestionStrategy strategy = strategyFactory.GetStrategy(eq.Question.QuestionType);
                string clientOptionsJson = strategy.BuildClientOptionsJson(eq.Question.OptionsJson, exam.ShuffleOptions);

                paper.Questions.Add(new ExamQuestionClientViewModel
                {
                    QuestionId = eq.QuestionId,
                    DisplayOrder = displayIndex++,
                    QuestionType = eq.Question.QuestionType,
                    MaxScore = eq.Score,
                    ContentHtml = eq.Question.ContentHtml,
                    ClientOptionsJson = clientOptionsJson,
                    SavedStudentAnswerJson = null,
                    SavedAnswerVersion = null,
                    IsFlagged = false
                });
            }

            return paper;
        }

        internal static bool ValidPreviewAnswers(IList<ExamQuestion> questions, IList<TeacherPreviewAnswerItem> answers)
        {
            if (answers == null) return true;
            if (answers.Count > QuestionJson.MaxBatchAnswers) return false;
            var types = questions.Where(eq => eq.Question != null).ToDictionary(eq => eq.QuestionId, eq => eq.Question.QuestionType);
            int total = 0;
            var seen = new HashSet<int>();
            foreach (var item in answers)
            {
                if (item == null || !seen.Add(item.QuestionId) || !types.TryGetValue(item.QuestionId, out var type))
                    return false;
                if (string.IsNullOrEmpty(item.StudentAnswerJson)) continue; // unanswered in preview only
                if (!QuestionJson.ValidStudentAnswerFor(item.StudentAnswerJson, type)) return false;
                total += item.StudentAnswerJson.Length;
                if (total > QuestionJson.MaxBatchCharacters) return false;
            }
            return true;
        }

        internal static TeacherPreviewGradeResultViewModel GradePreviewQuestions(
            int examId,
            IList<ExamQuestion> examQuestions,
            IList<TeacherPreviewAnswerItem> submittedAnswers,
            IQuestionStrategyFactory strategyFactory)
        {
            var questionLookup = (examQuestions ?? new List<ExamQuestion>())
                .Where(eq => eq != null && eq.Question != null)
                .ToDictionary(eq => eq.QuestionId, eq => eq);

            var answerItems = submittedAnswers ?? new List<TeacherPreviewAnswerItem>();
            var seenIds = new HashSet<int>();
            var result = new TeacherPreviewGradeResultViewModel
            {
                ExamId = examId
            };

            decimal totalScore = 0m;
            decimal maxPossible = 0m;

            foreach (var item in answerItems)
            {
                if (item == null || !seenIds.Add(item.QuestionId))
                    continue;

                if (!questionLookup.TryGetValue(item.QuestionId, out ExamQuestion eq))
                    continue;

                Question q = eq.Question;
                IQuestionStrategy strategy = strategyFactory.GetStrategy(q.QuestionType);
                var outcome = strategy.Grade(q.AnswerKeyJson, item.StudentAnswerJson, eq.Score, q.ScoringRule);

                bool requiresManual = outcome.IsSuccess && outcome.Data != null && outcome.Data.RequiresManualGrading;
                bool isCorrect = outcome.IsSuccess && outcome.Data != null && outcome.Data.IsFullCorrect;
                decimal earned = (outcome.IsSuccess && outcome.Data != null) ? outcome.Data.EarnedScore : 0m;

                maxPossible += eq.Score;
                totalScore += earned;
                if (requiresManual) result.ManualGradingCount++;
                else if (isCorrect) result.CorrectCount++;

                result.Details.Add(new TeacherPreviewQuestionGradeViewModel
                {
                    QuestionId = eq.QuestionId,
                    IsCorrect = isCorrect,
                    RequiresManualGrading = requiresManual,
                    EarnedScore = earned,
                    MaxScore = eq.Score,
                    ExplanationHtml = itexam_v2.Helpers.Security.RichTextHtml.Sanitize(q.ExplanationHtml)
                });
            }

            result.TotalQuestions = result.Details.Count;
            result.TotalScore = totalScore;
            result.MaxPossibleScore = maxPossible;
            return result;
        }

        internal static List<ExamQuestion> BuildAttemptQuestionList(Exam exam, IList<ExamQuestion> activeQuestions)
        {
            // Null/blank means intentionally use the full pool. A malformed
            // nonempty stored matrix is not permission to invent a full-pool exam.
            if (!ExamQuestionMatrix.TryParse(exam.QuestionMatrixJson, out var counts))
                return null;
            if (counts == null)
            {
                var fullPool = activeQuestions.ToList();
                if (exam.ShuffleQuestions)
                    ShuffleList(fullPool);
                return fullPool;
            }

            var result = new List<ExamQuestion>();
            foreach (var group in activeQuestions.GroupBy(eq => eq.Question.QuestionType).OrderBy(group => group.Key))
            {
                if (!counts.TryGetValue(group.Key, out int count) || count == 0)
                    continue;
                var pool = group.ToList();
                ShuffleList(pool);
                result.AddRange(pool.Take(count));
            }
            return result;
        }

        private static void ShuffleList<T>(IList<T> list)
        {
            if (list == null || list.Count <= 1) return;
            for (int i = list.Count - 1; i > 0; i--)
            {
                int swapIndex = RandomInstance.Next(i + 1);
                T temp = list[i];
                list[i] = list[swapIndex];
                list[swapIndex] = temp;
            }
        }

        #endregion
    }

    /// <summary>
    /// Durable authenticated student/exam room-code throttle shared across IIS workers.
    /// Depends on migration AddLocalLoginThrottle (one shared bucket table). The
    /// namespace-separated SHA256 key contains only a digest of numeric identifiers, not the code.
    /// Compare in application memory; SQL receives only the boolean match and digest.
    /// </summary>
    internal static class RoomCodeAttemptLimiter
    {
        internal enum Decision { Allowed, Incorrect, Throttled, Unavailable }
        internal const int MaxFailures = 8;
        internal const int WindowSeconds = 300;
        private static int _cleanupCounter;
        internal static string BucketKey(int studentId, int examId)
        {
            string scope = FormattableString.Invariant($"itexam.room-code.v1:{studentId}:{examId}");
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(scope))).Replace("-", "").ToLowerInvariant();
        }

        internal static async Task<Decision> CheckAsync(ItExamDbContext db, int studentId, int examId, string expected, string provided)
        {
            if (string.IsNullOrWhiteSpace(expected)) return Decision.Allowed;
            bool matches = provided != null && provided.Length <= 256 &&
                string.Equals(expected.Trim(), provided.Trim(), StringComparison.OrdinalIgnoreCase);
            string key = BucketKey(studentId, examId);
            try
            {
                int outcome;
                using (var transaction = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
                {
                    outcome = await db.Database.SqlQuery<int>(@"
SET NOCOUNT ON;
DECLARE @locked int;
EXEC @locked = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive',
    @LockOwner='Transaction', @LockTimeout=3000;
IF @locked < 0 BEGIN SELECT 3; RETURN; END;

DECLARE @now datetime2(3) = SYSUTCDATETIME(), @count int, @expires datetime2(3);
SELECT @count=AttemptCount, @expires=ExpiresAtUtc
FROM dbo.LocalLoginThrottleBuckets WITH (UPDLOCK)
WHERE BucketKey=@key;

IF @expires > @now AND @count >= @maximum BEGIN SELECT 2; RETURN; END;
IF @matches = 1
BEGIN
    DELETE dbo.LocalLoginThrottleBuckets WHERE BucketKey=@key;
    SELECT 0; RETURN;
END;

IF @count IS NULL
    INSERT dbo.LocalLoginThrottleBuckets(BucketKey, ExpiresAtUtc, AttemptCount)
        VALUES (@key, DATEADD(second, @windowSeconds, @now), 1);
ELSE IF @expires <= @now
    UPDATE dbo.LocalLoginThrottleBuckets
        SET AttemptCount=1, ExpiresAtUtc=DATEADD(second, @windowSeconds, @now) WHERE BucketKey=@key;
ELSE
    UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=AttemptCount+1 WHERE BucketKey=@key;
SELECT 1;",
                        new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = "ITExam.RoomCode." + key },
                        new SqlParameter("@key", SqlDbType.Char, 64) { Value = key },
                        new SqlParameter("@matches", SqlDbType.Bit) { Value = matches },
                        new SqlParameter("@maximum", SqlDbType.Int) { Value = MaxFailures },
                        new SqlParameter("@windowSeconds", SqlDbType.Int) { Value = WindowSeconds }).SingleAsync();
                    transaction.Commit();
                }

                // Bounded maintenance outside the per-room transaction so cohorts
                // using only Google sign-in still retire old operational buckets.
                if ((Interlocked.Increment(ref _cleanupCounter) & 31) == 0)
                {
                    int? priorTimeout = db.Database.CommandTimeout;
                    try
                    {
                        db.Database.CommandTimeout = 2;
                        await db.Database.ExecuteSqlCommandAsync(@"
DELETE TOP(32) FROM dbo.LocalLoginThrottleBuckets WITH (READPAST, READCOMMITTEDLOCK)
WHERE ExpiresAtUtc < DATEADD(hour,-1,SYSUTCDATETIME());");
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("Room code throttle cleanup failed ({0}).", ex.GetType().Name);
                    }
                    finally { db.Database.CommandTimeout = priorTimeout; }
                }
                return outcome == 0 ? Decision.Allowed : outcome == 1 ? Decision.Incorrect :
                    outcome == 2 ? Decision.Throttled : Decision.Unavailable;
            }
            catch (Exception ex)
            {
                // A missing migration, SQL outage or lock failure cannot bypass the code
                // throttle. No code, key or SQL error body is included in logs/results.
                Trace.TraceWarning("Room code throttle unavailable ({0}).", ex.GetType().Name);
                return Decision.Unavailable;
            }
        }
    }

}
