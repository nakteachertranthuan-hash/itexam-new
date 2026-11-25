using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions;

namespace itexam_v2.Services.Exams
{
    public interface IExamWorkflowService
    {
        Task<model_Result<List<ExamCatalogItemViewModel>>> GetAvailableExamsForStudentAsync(UserSessionModel currentUser);
        Task<model_Result<ExamPaperViewModel>> StartOrResumeAttemptAsync(int examId, string accessCode = null);
        Task<model_Result<bool>> SaveSingleAnswerAsync(SaveAnswerInputModel input);
        Task<model_Result<ExamAttemptResultViewModel>> SubmitAndGradeExamAsync(SubmitExamInputModel input);
        Task<model_Result<ExamAttemptResultViewModel>> GetAttemptResultAsync(int attemptId, UserSessionModel currentUser);
    }

    public class ExamWorkflowService : IExamWorkflowService
    {
        private const int NetworkGracePeriodSeconds = 30;

        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IQuestionStrategyFactory _questionStrategyFactory;
        private readonly IAccessScopeService _accessScope;

        [ThreadStatic]
        private static Random _localRandom;
        private static Random RandomInstance => _localRandom ?? (_localRandom = new Random(Guid.NewGuid().GetHashCode()));

        public ExamWorkflowService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IQuestionStrategyFactory questionStrategyFactory,
            IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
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

            GradeLevel studentGrade = currentUser.Grade.Value;
            int studentId = currentUser.UserId;
            int? studentSchoolId = currentUser.SchoolId;

            var rawExams = await _db.Exams
                .AsNoTracking()
                .Where(e => e.Grade == studentGrade
                            && e.IsPublished
                            && (e.SchoolId == null || e.SchoolId == studentSchoolId))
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
                    UsedAttempts = e.ExamAttempts.Count(a => a.StudentId == studentId && a.Status != ExamAttemptStatus.Doing),
                    HighestScore = e.ExamAttempts
                        .Where(a => a.StudentId == studentId && a.Status != ExamAttemptStatus.Doing)
                        .Max(a => (decimal?)a.TotalScore),
                    HasActiveAttempt = e.ExamAttempts.Any(a => a.StudentId == studentId && a.Status == ExamAttemptStatus.Doing)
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
                HasActiveAttempt = e.HasActiveAttempt
            }).ToList();

            return model_Result<List<ExamCatalogItemViewModel>>.Success(exams);
        }

        public async Task<model_Result<ExamPaperViewModel>> StartOrResumeAttemptAsync(int examId, string accessCode = null)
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

            var exam = await _db.Exams
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == examId && e.IsPublished);

            if (exam == null)
            {
                return model_Result<ExamPaperViewModel>.Fail("Không tìm thấy đề kiểm tra hoặc đề kiểm tra đã đóng.");
            }

            if (!_accessScope.CanStudentAccessMaterial(student, exam.SchoolId, exam.Grade, student.Grade.Value))
            {
                return model_Result<ExamPaperViewModel>.Fail("Đề kiểm tra này không thuộc Khối hoặc Trường học của bạn.");
            }

            var activeQuestions = exam.ExamQuestions
                .Where(eq => eq.Question != null && eq.Question.IsActive)
                .OrderBy(eq => eq.OrderIndex)
                .ToList();

            if (activeQuestions.Count == 0)
            {
                return model_Result<ExamPaperViewModel>.Fail("Đề kiểm tra này chưa có câu hỏi nào.");
            }

            DateTime now = DateTime.Now;

            var activeAttempt = await _db.ExamAttempts
                .Include(a => a.Answers)
                .FirstOrDefaultAsync(a =>
                    a.ExamId == examId &&
                    a.StudentId == student.UserId &&
                    a.Status == ExamAttemptStatus.Doing);

            if (activeAttempt != null)
            {
                if (activeAttempt.ExpiresAt > now)
                {
                    var resumedPaper = BuildExamPaperViewModel(exam, activeAttempt, activeQuestions);
                    return model_Result<ExamPaperViewModel>.Success(resumedPaper, "Đã khôi phục bài làm đang diễn ra của bạn.");
                }

                await GradeAndFinalizeAttemptInternalAsync(activeAttempt, activeQuestions, isTimeout: true);
            }

            if (!string.IsNullOrWhiteSpace(exam.AccessCode))
            {
                string expectedCode = exam.AccessCode.Trim();
                string providedCode = (accessCode ?? string.Empty).Trim();

                if (!string.Equals(expectedCode, providedCode, StringComparison.OrdinalIgnoreCase))
                {
                    return model_Result<ExamPaperViewModel>.Fail(
                        "Mã kỳ kiểm tra không chính xác hoặc chưa được nhập. Vui lòng hỏi giáo viên để lấy mã vào phòng thi.");
                }
            }

            int completedAttemptsCount = await _db.ExamAttempts
                .CountAsync(a =>
                    a.ExamId == examId &&
                    a.StudentId == student.UserId &&
                    a.Status != ExamAttemptStatus.Doing);

            if (exam.MaxAttempts > 0 && completedAttemptsCount >= exam.MaxAttempts)
            {
                return model_Result<ExamPaperViewModel>.Fail($"Bạn đã sử dụng hết số lượt làm bài cho phép ({exam.MaxAttempts} lượt).");
            }

            var orderedExamQuestions = BuildAttemptQuestionList(exam, activeQuestions);
            if (orderedExamQuestions.Count == 0)
                return model_Result<ExamPaperViewModel>.Fail("Không còn câu hỏi khả dụng theo ma trận của đề kiểm tra.");

            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    var newAttempt = new ExamAttempt
                    {
                        ExamId = exam.Id,
                        StudentId = student.UserId,
                        AttemptNumber = completedAttemptsCount + 1,
                        StartTime = now,
                        ExpiresAt = now.AddMinutes(exam.DurationMinutes > 0 ? exam.DurationMinutes : 45),
                        TotalScore = 0m,
                        Status = ExamAttemptStatus.Doing
                    };

                    _db.ExamAttempts.Add(newAttempt);
                    await _db.SaveChangesAsync();

                    foreach (var eq in orderedExamQuestions)
                    {
                        _db.ExamAttemptAnswers.Add(new ExamAttemptAnswer
                        {
                            AttemptId = newAttempt.Id,
                            QuestionId = eq.QuestionId,
                            StudentAnswerJson = null,
                            IsCorrect = false,
                            EarnedScore = 0m,
                            MaxScoreAtStart = eq.Score,
                            UpdatedAt = now
                        });
                    }

                    await _db.SaveChangesAsync();
                    transaction.Commit();

                    var paper = BuildExamPaperViewModel(exam, newAttempt, activeQuestions);
                    return model_Result<ExamPaperViewModel>.Success(paper, "Bắt đầu làm bài kiểm tra.");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<ExamPaperViewModel>.Fail($"Không thể khởi tạo lượt làm bài: {ex.Message}");
                }
            }
        }

        public async Task<model_Result<bool>> SaveSingleAnswerAsync(SaveAnswerInputModel input)
        {
            if (input == null || input.AttemptId <= 0 || input.QuestionId <= 0)
            {
                return model_Result<bool>.Fail("Dữ liệu lưu câu trả lời không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: false, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            int studentId = verifySession.Data.UserId;
            DateTime now = DateTime.Now;

            var attempt = await _db.ExamAttempts
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == input.AttemptId && a.StudentId == studentId);

            if (attempt == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy lượt làm bài của bạn.");
            }

            if (attempt.Status != ExamAttemptStatus.Doing)
            {
                return model_Result<bool>.Fail("Bài kiểm tra này đã được nộp, không thể chỉnh sửa thêm.");
            }

            if (now > attempt.ExpiresAt.AddSeconds(NetworkGracePeriodSeconds))
            {
                return model_Result<bool>.Fail("Đã hết thời gian làm bài.");
            }

            var answerRecord = await _db.ExamAttemptAnswers
                .FirstOrDefaultAsync(ans => ans.AttemptId == input.AttemptId && ans.QuestionId == input.QuestionId);

            if (answerRecord == null)
            {
                return model_Result<bool>.Fail("Câu hỏi không thuộc đề kiểm tra này.");
            }

            answerRecord.StudentAnswerJson = input.StudentAnswerJson;
            answerRecord.UpdatedAt = now;

            await _db.SaveChangesAsync();
            return model_Result<bool>.Success(true, "Đã lưu câu trả lời.");
        }

        public async Task<model_Result<ExamAttemptResultViewModel>> SubmitAndGradeExamAsync(SubmitExamInputModel input)
        {
            if (input == null || input.AttemptId <= 0)
            {
                return model_Result<ExamAttemptResultViewModel>.Fail("Yêu cầu nộp bài không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return model_Result<ExamAttemptResultViewModel>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            int studentId = verifySession.Data.UserId;

            var attempt = await _db.ExamAttempts
                .Include(a => a.Answers)
                .FirstOrDefaultAsync(a => a.Id == input.AttemptId && a.StudentId == studentId);

            if (attempt == null)
            {
                return model_Result<ExamAttemptResultViewModel>.Fail("Không tìm thấy lượt làm bài.");
            }

            if (attempt.Status != ExamAttemptStatus.Doing)
            {
                return await GetAttemptResultAsync(attempt.Id, verifySession.Data);
            }

            var examQuestions = await _db.ExamQuestions
                .Include(eq => eq.Question)
                .AsNoTracking()
                .Where(eq => eq.ExamId == attempt.ExamId)
                .ToListAsync();

            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    if (input.FinalAnswers != null && input.FinalAnswers.Count > 0)
                    {
                        var answerLookup = attempt.Answers.ToDictionary(a => a.QuestionId, a => a);
                        foreach (var finalAns in input.FinalAnswers)
                        {
                            if (answerLookup.TryGetValue(finalAns.QuestionId, out ExamAttemptAnswer dbAns) &&
                                !string.IsNullOrWhiteSpace(finalAns.StudentAnswerJson))
                            {
                                dbAns.StudentAnswerJson = finalAns.StudentAnswerJson;
                                dbAns.UpdatedAt = DateTime.Now;
                            }
                        }
                    }

                    bool isLateOrTimeout = input.IsTimeoutAutoSubmit ||
                                           DateTime.Now > attempt.ExpiresAt.AddSeconds(NetworkGracePeriodSeconds);

                    await GradeAndFinalizeAttemptInternalAsync(attempt, examQuestions, isLateOrTimeout);
                    transaction.Commit();
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<ExamAttemptResultViewModel>.Fail($"Lỗi hệ thống khi chấm điểm bài thi: {ex.Message}");
                }
            }

            return await GetAttemptResultAsync(attempt.Id, verifySession.Data);
        }

        public async Task<model_Result<ExamAttemptResultViewModel>> GetAttemptResultAsync(int attemptId, UserSessionModel currentUser)
        {
            if (currentUser == null)
            {
                return model_Result<ExamAttemptResultViewModel>.SessionFail(SessionVerifyStatus.SessionExpired, "Vui lòng đăng nhập.");
            }

            var attempt = await _db.ExamAttempts
                .Include(a => a.Exam)
                .Include(a => a.Student.SchoolClass)
                .Include(a => a.Answers.Select(answer => answer.Question))
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == attemptId);

            if (attempt == null)
            {
                return model_Result<ExamAttemptResultViewModel>.Fail("Không tìm thấy kết quả lượt làm bài.");
            }

            if (!await _accessScope.CanAccessStudentAsync(currentUser, attempt.StudentId))
            {
                return model_Result<ExamAttemptResultViewModel>.Fail("Bạn không có quyền xem kết quả bài kiểm tra này.");
            }

            if (!CanReviewAttempt(attempt.Status))
            {
                return model_Result<ExamAttemptResultViewModel>.Fail("Chỉ có thể xem kết quả sau khi nộp bài.");
            }

            var examQuestions = await _db.ExamQuestions
                .Include(eq => eq.Question)
                .AsNoTracking()
                .Where(eq => eq.ExamId == attempt.ExamId)
                .ToDictionaryAsync(eq => eq.QuestionId, eq => eq);

            var resultVm = new ExamAttemptResultViewModel
            {
                AttemptId = attempt.Id,
                ExamId = attempt.ExamId,
                ExamTitle = attempt.Exam?.Title,
                StudentFullName = attempt.Student?.FullName,
                ClassName = attempt.Student?.SchoolClass?.ClassName,
                AttemptNumber = attempt.AttemptNumber,
                StartTime = attempt.StartTime,
                SubmitTime = attempt.SubmitTime ?? DateTime.Now,
                TotalScore = attempt.TotalScore,
                Status = attempt.Status
            };

            PopulateAttemptReviews(resultVm, attempt.Answers, examQuestions);
            return model_Result<ExamAttemptResultViewModel>.Success(resultVm);
        }

        #region --- Các hàm xử lý nội bộ ---

        internal static bool CanReviewAttempt(ExamAttemptStatus status)
        {
            return status == ExamAttemptStatus.Submitted || status == ExamAttemptStatus.TimeoutSubmitted;
        }

        internal static void PopulateAttemptReviews(ExamAttemptResultViewModel result,
            IEnumerable<ExamAttemptAnswer> answers, IDictionary<int, ExamQuestion> examQuestions)
        {
            int order = 1;
            foreach (var ans in answers.OrderBy(a => a.Id))
            {
                examQuestions.TryGetValue(ans.QuestionId, out ExamQuestion eq);
                var question = ans.Question ?? eq?.Question;
                if (question == null)
                {
                    continue;
                }

                result.QuestionReviews.Add(new ExamQuestionReviewViewModel
                {
                    QuestionId = ans.QuestionId,
                    DisplayOrder = order++,
                    QuestionType = question.QuestionType,
                    ContentHtml = question.ContentHtml,
                    OptionsJson = question.OptionsJson,
                    AnswerKeyJson = question.AnswerKeyJson,
                    StudentAnswerJson = ans.StudentAnswerJson,
                    IsCorrect = ans.IsCorrect,
                    EarnedScore = ans.EarnedScore,
                    MaxScore = ans.IsCorrect && !ans.MaxScoreAtStart.HasValue
                        ? ans.EarnedScore
                        : GetAttemptAnswerMaxScore(ans, eq),
                    ExplanationHtml = question.ExplanationHtml
                });
            }

            SetAttemptTotals(result);
        }

        internal static void SetAttemptTotals(ExamAttemptResultViewModel result)
        {
            result.TotalQuestions = result.QuestionReviews.Count;
            result.FullyCorrectCount = result.QuestionReviews.Count(r => r.IsCorrect);
            result.MaxPossibleScore = result.QuestionReviews.Sum(r => r.MaxScore);
        }

        internal static decimal GetAttemptAnswerMaxScore(ExamAttemptAnswer answer, ExamQuestion currentPick)
        {
            return answer.MaxScoreAtStart ?? Math.Max(answer.EarnedScore, currentPick?.Score ?? 0m);
        }

        private async Task GradeAndFinalizeAttemptInternalAsync(
            ExamAttempt attempt,
            IList<ExamQuestion> examQuestions,
            bool isTimeout)
        {
            var questionLookup = examQuestions.ToDictionary(eq => eq.QuestionId, eq => eq);
            decimal totalEarned = 0m;

            foreach (var studentAns in attempt.Answers)
            {
                if (!questionLookup.TryGetValue(studentAns.QuestionId, out ExamQuestion eq) || eq.Question == null)
                {
                    continue;
                }

                Question question = eq.Question;
                IQuestionStrategy strategy = _questionStrategyFactory.GetStrategy(question.QuestionType);

                var gradeOutcome = strategy.Grade(
                    question.AnswerKeyJson,
                    studentAns.StudentAnswerJson,
                    GetAttemptAnswerMaxScore(studentAns, eq),
                    question.ScoringRule);

                if (gradeOutcome.IsSuccess && gradeOutcome.Data != null)
                {
                    studentAns.IsCorrect = gradeOutcome.Data.IsFullCorrect;
                    studentAns.EarnedScore = gradeOutcome.Data.EarnedScore;
                    totalEarned += gradeOutcome.Data.EarnedScore;
                }
                else
                {
                    studentAns.IsCorrect = false;
                    studentAns.EarnedScore = 0m;
                }
            }

            attempt.TotalScore = Math.Round(totalEarned, 2);
            attempt.SubmitTime = DateTime.Now;
            attempt.Status = isTimeout ? ExamAttemptStatus.TimeoutSubmitted : ExamAttemptStatus.Submitted;

            await _db.SaveChangesAsync();
        }

        private ExamPaperViewModel BuildExamPaperViewModel(
            Exam exam,
            ExamAttempt attempt,
            IList<ExamQuestion> examQuestions)
        {
            var questionLookup = examQuestions.ToDictionary(eq => eq.QuestionId, eq => eq);
            int remainingSecs = (int)Math.Max(0, (attempt.ExpiresAt - DateTime.Now).TotalSeconds);

            var paper = new ExamPaperViewModel
            {
                AttemptId = attempt.Id,
                ExamId = exam.Id,
                ExamTitle = exam.Title,
                AttemptNumber = attempt.AttemptNumber,
                DurationMinutes = exam.DurationMinutes,
                StartTime = attempt.StartTime,
                ExpiresAt = attempt.ExpiresAt,
                RemainingSeconds = remainingSecs
            };

            int displayIndex = 1;
            foreach (var ansRecord in attempt.Answers.OrderBy(a => a.Id))
            {
                if (!questionLookup.TryGetValue(ansRecord.QuestionId, out ExamQuestion eq) || eq.Question == null)
                {
                    continue;
                }

                IQuestionStrategy strategy = _questionStrategyFactory.GetStrategy(eq.Question.QuestionType);
                string clientOptionsJson = strategy.BuildClientOptionsJson(eq.Question.OptionsJson, exam.ShuffleOptions);

                paper.Questions.Add(new ExamQuestionClientViewModel
                {
                    QuestionId = eq.QuestionId,
                    DisplayOrder = displayIndex++,
                    QuestionType = eq.Question.QuestionType,
                    MaxScore = GetAttemptAnswerMaxScore(ansRecord, eq),
                    ContentHtml = eq.Question.ContentHtml,
                    ClientOptionsJson = clientOptionsJson,
                    SavedStudentAnswerJson = ansRecord.StudentAnswerJson
                });
            }

            return paper;
        }

        internal static List<ExamQuestion> BuildAttemptQuestionList(Exam exam, IList<ExamQuestion> activeQuestions)
        {
            if (!ExamQuestionMatrix.TryParse(exam.QuestionMatrixJson, out var counts) || counts == null)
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
}