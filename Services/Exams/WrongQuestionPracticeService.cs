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
    public interface IWrongQuestionPracticeService
    {
        Task<model_Result<WrongQuestionPracticePageViewModel>> GetWrongQuestionsAsync(
            UserSessionModel student,
            int? examId = null,
            bool includeMastered = false);

        Task<model_Result<WrongQuestionPracticeCheckResultViewModel>> CheckPracticeAnswerAsync(
            WrongQuestionPracticeCheckInputModel input,
            UserSessionModel student);
    }

    /// <summary>
    /// Khu vực ôn tập câu làm sai của học sinh: tổng hợp câu tự chấm làm sai từ các lượt thi đã nộp,
    /// chấm luyện tập độc lập và tuyệt đối không làm thay đổi điểm hay lượt thi chính thức.
    /// </summary>
    public class WrongQuestionPracticeService : IWrongQuestionPracticeService
    {
        private readonly ItExamDbContext _db;
        private readonly IQuestionStrategyFactory _questionStrategyFactory;

        public WrongQuestionPracticeService(
            ItExamDbContext db,
            IQuestionStrategyFactory questionStrategyFactory)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _questionStrategyFactory = questionStrategyFactory ?? throw new ArgumentNullException(nameof(questionStrategyFactory));
        }

        internal class WrongAnswerProjection
        {
            public int QuestionId { get; set; }
            // Only immutable released snapshot fields are selected by the SQL query.
            public int AnswerId { get; set; }
            public QuestionType? SnapshotType { get; set; }
            public QuestionScoringRule? SnapshotRule { get; set; }
            public string SnapshotContent { get; set; }
            public string SnapshotOptions { get; set; }
            public string SnapshotKey { get; set; }
            public string SnapshotExplanation { get; set; }
            public Question Question { get; set; }
            public int ExamId { get; set; }
            public string ExamTitle { get; set; }
            public DateTime SubmittedAt { get; set; }
        }

        // Both list and grading endpoints must use the same disclosure policy.
        internal static IQueryable<ExamAttemptAnswer> PublishedWrongAnswers(
            IQueryable<ExamAttemptAnswer> answers, int studentId, int schoolId)
        {
            return answers.Where(a => a.Attempt.StudentId == studentId
                && (a.Attempt.Status == ExamAttemptStatus.Submitted || a.Attempt.Status == ExamAttemptStatus.TimeoutSubmitted)
                && !a.Attempt.VoidedAtUtc.HasValue
                && a.Attempt.Exam.SchoolId == schoolId
                && a.Attempt.Exam.AllowStudentViewResult
                && !a.IsCorrect
                && a.Question != null
                && a.Question.IsActive
                && a.QuestionTypeAtStart.HasValue
                && a.ScoringRuleAtStart.HasValue
                && a.QuestionTypeAtStart != QuestionType.CloudPractice
                && !a.RequiresManualGrading);
        }

        private static IQueryable<WrongAnswerProjection> ReleasedSnapshotRows(IQueryable<ExamAttemptAnswer> answers)
        {
            return answers.Select(a => new WrongAnswerProjection
            {
                AnswerId = a.Id,
                QuestionId = a.QuestionId,
                ExamId = a.Attempt.ExamId,
                ExamTitle = a.Attempt.Exam.Title,
                SubmittedAt = a.Attempt.SubmitTime ?? a.Attempt.StartTime,
                SnapshotType = a.QuestionTypeAtStart,
                SnapshotRule = a.ScoringRuleAtStart,
                SnapshotContent = a.ContentHtmlAtStart,
                SnapshotOptions = a.OptionsJsonAtStart,
                SnapshotKey = a.AnswerKeyJsonAtStart,
                SnapshotExplanation = a.ExplanationHtmlAtStart
            });
        }

        private static IEnumerable<WrongAnswerProjection> ValidReleasedSnapshots(IEnumerable<WrongAnswerProjection> rows)
        {
            foreach (var row in rows)
            {
                if (!row.SnapshotType.HasValue || !row.SnapshotRule.HasValue ||
                    !Enum.IsDefined(typeof(QuestionType), row.SnapshotType.Value) ||
                    !Enum.IsDefined(typeof(QuestionScoringRule), row.SnapshotRule.Value) ||
                    row.SnapshotType == QuestionType.CloudPractice ||
                    !QuestionJson.KeyMatchesOptions(row.SnapshotType.Value, row.SnapshotOptions, row.SnapshotKey))
                    continue;
                row.Question = new Question
                {
                    Id = row.QuestionId, IsActive = true,
                    QuestionType = row.SnapshotType.Value, ScoringRule = row.SnapshotRule.Value,
                    ContentHtml = row.SnapshotContent, OptionsJson = row.SnapshotOptions,
                    AnswerKeyJson = row.SnapshotKey, ExplanationHtml = row.SnapshotExplanation
                };
                yield return row;
            }
        }

        public async Task<model_Result<WrongQuestionPracticePageViewModel>> GetWrongQuestionsAsync(
            UserSessionModel student,
            int? examId = null,
            bool includeMastered = false)
        {
            if (student == null || !student.IsStudent || !student.SchoolId.HasValue)
            {
                return model_Result<WrongQuestionPracticePageViewModel>.Fail("Chức năng ôn tập câu làm sai chỉ dành cho học sinh đã hoàn tất hồ sơ.");
            }

            int studentId = student.UserId;
            int schoolId = student.SchoolId.Value;

            var candidates = await ReleasedSnapshotRows(
                    PublishedWrongAnswers(_db.ExamAttemptAnswers.AsNoTracking(), studentId, schoolId))
                .ToListAsync();
            var wrongRows = ValidReleasedSnapshots(candidates).ToList();

            var progressRows = await _db.StudentWrongQuestionProgresses
                .AsNoTracking()
                .Where(p => p.StudentId == studentId)
                .ToListAsync();

            var vm = BuildWrongQuestionPage(wrongRows, progressRows, examId, includeMastered, _questionStrategyFactory);
            return model_Result<WrongQuestionPracticePageViewModel>.Success(vm);
        }

        public async Task<model_Result<WrongQuestionPracticeCheckResultViewModel>> CheckPracticeAnswerAsync(
            WrongQuestionPracticeCheckInputModel input,
            UserSessionModel student)
        {
            if (input == null || input.QuestionId <= 0 || string.IsNullOrWhiteSpace(input.StudentAnswerJson))
            {
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Dữ liệu câu trả lời ôn tập không hợp lệ.");
            }

            if (student == null || !student.IsStudent || !student.SchoolId.HasValue)
            {
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Chức năng ôn tập câu làm sai chỉ dành cho học sinh.");
            }

            int studentId = student.UserId;
            int schoolId = student.SchoolId.Value;

            // Xác minh câu hỏi thực sự nằm trong tập câu làm sai của chính học sinh (chống dò câu hỏi trái phép)
            var candidates = await ReleasedSnapshotRows(PublishedWrongAnswers(_db.ExamAttemptAnswers.AsNoTracking(), studentId, schoolId)
                .Where(a => a.QuestionId == input.QuestionId))
                .OrderByDescending(a => a.SubmittedAt).ThenByDescending(a => a.AnswerId)
                .ToListAsync();
            var latestWrong = ValidReleasedSnapshots(candidates).FirstOrDefault();

            if (latestWrong == null || latestWrong.Question == null)
            {
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Câu hỏi ôn tập không khả dụng hoặc chưa được công bố.");
            }

            Question question = latestWrong.Question;
            if (!QuestionJson.ValidStudentAnswerFor(input.StudentAnswerJson, question.QuestionType))
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Dữ liệu câu trả lời ôn tập không hợp lệ.");
            if (!QuestionJson.KeyMatchesOptions(question.QuestionType, question.OptionsJson, question.AnswerKeyJson))
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Dữ liệu đáp án gốc cần giáo viên kiểm tra.");
            DateTime lastWrongUtc = ToUtcSafe(latestWrong.SubmittedAt);

            IQuestionStrategy strategy = _questionStrategyFactory.GetStrategy(question.QuestionType);
            var gradeOutcome = strategy.Grade(question.AnswerKeyJson, input.StudentAnswerJson, 1m, question.ScoringRule);
            if (!gradeOutcome.IsSuccess || gradeOutcome.Data == null)
            {
                return model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail(
                    gradeOutcome.Message ?? "Không thể chấm câu trả lời ôn tập.");
            }

            bool isCorrect = gradeOutcome.Data.IsFullCorrect;
            DateTime nowUtc = DateTime.UtcNow;

            var progress = await _db.StudentWrongQuestionProgresses
                .FirstOrDefaultAsync(p => p.StudentId == studentId && p.QuestionId == question.Id);

            if (progress == null)
            {
                progress = new StudentWrongQuestionProgress
                {
                    StudentId = studentId,
                    QuestionId = question.Id,
                    LastWrongAtUtc = lastWrongUtc
                };
                _db.StudentWrongQuestionProgresses.Add(progress);
            }

            ApplyPracticeOutcome(progress, isCorrect, lastWrongUtc, nowUtc);
            await _db.SaveChangesAsync();

            return model_Result<WrongQuestionPracticeCheckResultViewModel>.Success(
                new WrongQuestionPracticeCheckResultViewModel
                {
                    QuestionId = question.Id,
                    IsCorrect = isCorrect,
                    IsMastered = progress.IsMastered,
                    PracticeAttempts = progress.PracticeAttempts,
                    CorrectPracticeCount = progress.CorrectPracticeCount,
                    ExplanationHtml = itexam_v2.Helpers.Security.RichTextHtml.Sanitize(question.ExplanationHtml)
                },
                isCorrect
                    ? "Chính xác! Câu hỏi đã được đánh dấu là đã nắm vững (không ảnh hưởng điểm kiểm tra chính thức)."
                    : "Chưa chính xác. Hãy xem gợi ý và thử lại nhé!");
        }

        internal static void ApplyPracticeOutcome(
            StudentWrongQuestionProgress progress,
            bool isCorrect,
            DateTime lastWrongAtUtc,
            DateTime practicedAtUtc)
        {
            if (progress == null) throw new ArgumentNullException(nameof(progress));

            progress.PracticeAttempts++;
            progress.LastWrongAtUtc = lastWrongAtUtc;
            progress.LastPracticedAtUtc = practicedAtUtc;
            if (isCorrect)
            {
                progress.CorrectPracticeCount++;
                progress.IsMastered = true;
            }
            else
            {
                progress.IsMastered = false;
            }
        }

        internal static WrongQuestionPracticePageViewModel BuildWrongQuestionPage(
            IList<WrongAnswerProjection> wrongRows,
            IList<StudentWrongQuestionProgress> progressRows,
            int? selectedExamId,
            bool includeMastered,
            IQuestionStrategyFactory strategyFactory)
        {
            var rows = (wrongRows ?? new List<WrongAnswerProjection>())
                .Where(r => r != null && r.Question != null && r.Question.IsActive && r.Question.QuestionType != QuestionType.CloudPractice)
                .ToList();

            var progressMap = (progressRows ?? new List<StudentWrongQuestionProgress>())
                .GroupBy(p => p.QuestionId)
                .ToDictionary(g => g.Key, g => g.First());

            var grouped = rows
                .GroupBy(r => r.QuestionId)
                .Select(g =>
                {
                    var ordered = g.OrderByDescending(x => x.SubmittedAt).ThenByDescending(x => x.AnswerId).ToList();
                    var latest = ordered[0];
                    progressMap.TryGetValue(g.Key, out StudentWrongQuestionProgress prog);

                    DateTime latestWrongUtc = ToUtcSafe(latest.SubmittedAt);
                    bool mastered = prog != null
                        && prog.IsMastered
                        && prog.LastPracticedAtUtc.HasValue
                        && prog.LastPracticedAtUtc.Value >= latestWrongUtc;

                    IQuestionStrategy strategy = strategyFactory.GetStrategy(latest.Question.QuestionType);
                    string clientOptionsJson = strategy.BuildClientOptionsJson(latest.Question.OptionsJson, shuffleOptions: true);

                    return new WrongQuestionPracticeItemViewModel
                    {
                        QuestionId = g.Key,
                        QuestionType = latest.Question.QuestionType,
                        ContentHtml = latest.Question.ContentHtml,
                        ClientOptionsJson = clientOptionsJson,
                        LatestExamId = latest.ExamId,
                        LatestExamTitle = latest.ExamTitle,
                        WrongTimesInExams = ordered.Count,
                        LastWrongAt = latest.SubmittedAt,
                        PracticeAttempts = prog?.PracticeAttempts ?? 0,
                        CorrectPracticeCount = prog?.CorrectPracticeCount ?? 0,
                        IsMastered = mastered
                    };
                })
                .OrderBy(x => x.IsMastered)
                .ThenByDescending(x => x.LastWrongAt)
                .ToList();

            var questionExamIds = rows
                .GroupBy(r => r.QuestionId)
                .ToDictionary(
                    g => g.Key,
                    g => new HashSet<int>(g.Select(x => x.ExamId)));

            var examFilters = rows
                .GroupBy(r => r.ExamId)
                .Select(g => new WrongQuestionExamFilterItem
                {
                    ExamId = g.Key,
                    ExamTitle = g.OrderByDescending(x => x.SubmittedAt).First().ExamTitle,
                    WrongCount = g.Select(x => x.QuestionId).Distinct().Count()
                })
                .OrderByDescending(f => f.WrongCount)
                .ThenBy(f => f.ExamTitle)
                .ToList();

            var filtered = grouped.AsEnumerable();
            if (selectedExamId.HasValue && selectedExamId.Value > 0)
            {
                filtered = filtered.Where(x =>
                    questionExamIds.TryGetValue(x.QuestionId, out HashSet<int> examSet)
                    && examSet.Contains(selectedExamId.Value));
            }

            if (!includeMastered)
            {
                filtered = filtered.Where(x => !x.IsMastered);
            }

            int masteredCount = grouped.Count(x => x.IsMastered);

            return new WrongQuestionPracticePageViewModel
            {
                SelectedExamId = selectedExamId,
                IncludeMastered = includeMastered,
                TotalWrongQuestions = grouped.Count,
                NeedReviewCount = grouped.Count - masteredCount,
                MasteredCount = masteredCount,
                ExamFilters = examFilters,
                Items = filtered.ToList()
            };
        }

        private static DateTime ToUtcSafe(DateTime dt)
        {
            if (dt.Kind == DateTimeKind.Utc) return dt;
            if (dt.Kind == DateTimeKind.Local) return dt.ToUniversalTime();
            return DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime();
        }
    }
}
