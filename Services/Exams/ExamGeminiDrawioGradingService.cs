using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;

namespace itexam_v2.Services.Exams
{
    internal sealed class ExamGeminiDrawioGradingService
    {
        internal const int MaxCriteriaLength = 4000;
        private const int FallbackBatchSize = 5;
        private static readonly TimeSpan BatchDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan MaxQuotaWait = TimeSpan.FromSeconds(60);
        private readonly ItExamDbContext _db;
        private readonly IExamPracticeService _practiceService;
        private readonly IGeminiGradingClient _gemini;
        private readonly Func<int, UserSessionModel, Task<int>> _finalizeExpired;
        private readonly Func<TimeSpan, Task> _delay;

        internal ExamGeminiDrawioGradingService(ItExamDbContext db, IExamPracticeService practiceService,
            IGeminiGradingClient gemini, Func<int, UserSessionModel, Task<int>> finalizeExpired, Func<TimeSpan, Task> delay = null)
        {
            _db = db;
            _practiceService = practiceService;
            _gemini = gemini;
            _finalizeExpired = finalizeExpired;
            _delay = delay ?? Task.Delay;
        }

        internal async Task<model_Result<GeminiGradingPreview>> GradeAsync(int examId, int classId, bool onlyUngraded,
            string customCriteria, UserSessionModel teacher)
        {
            if (!_gemini.Configured)
                return model_Result<GeminiGradingPreview>.Fail("Gemini chưa được cấu hình trên máy chủ.");
            customCriteria = customCriteria?.Trim();
            if (customCriteria?.Length > MaxCriteriaLength)
                return model_Result<GeminiGradingPreview>.Fail("Tiêu chí bổ sung không được vượt quá 4.000 ký tự.");

            var selection = await GetSelectionAsync(examId, classId, teacher);
            if (selection == null)
                return model_Result<GeminiGradingPreview>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này.");

            var attempts = await LoadAfterExpirySweepAsync(examId, teacher, () =>
                LatestAttempts(examId, classId, selection.SchoolId).AsNoTracking()
                    .Include(a => a.Student).Include(a => a.Answers.Select(x => x.Question)).ToListAsync());
            var ids = attempts.Select(a => a.Id).ToList();
            var artifacts = await _db.ExamPracticeArtifacts.AsNoTracking()
                .Where(a => ids.Contains(a.AttemptId) && a.SchoolId == selection.SchoolId && a.AppType == WorkspaceAppType.DrawIO)
                .Select(a => new { a.Id, a.AttemptId, a.QuestionId, a.StudentId, a.DrawingFileId, a.CaptureError })
                .ToListAsync();
            var images = artifacts.ToDictionary(a => (a.AttemptId, a.QuestionId));
            var drawings = new List<GeminiDrawing>();
            foreach (var attempt in attempts.OrderBy(a => a.Student.FullName).ThenBy(a => a.Id))
            {
                foreach (var answer in attempt.Answers.OrderBy(a => a.Id).Where(a => IsEligibleAnswer(a, onlyUngraded)))
                {
                    var row = new GeminiGradingRow
                    {
                        AttemptId = attempt.Id,
                        QuestionId = answer.QuestionId,
                        StudentName = attempt.Student.FullName,
                        FileName = ExamPracticeGradeWorkbook.BuildSubmissionFileName(attempt.Id, attempt.Student.FullName, answer.QuestionId) + ".png",
                        MaxScore = answer.MaxScoreAtStart,
                        CurrentScore = answer.ManualGradedAt.HasValue ? (decimal?)answer.EarnedScore : null,
                        GradeVersion = GradeVersion(answer)
                    };
                    var drawing = new GeminiDrawing { Row = row, Criteria = Criteria(answer, customCriteria) };
                    drawings.Add(drawing);
                    if (!row.MaxScore.HasValue || string.IsNullOrWhiteSpace(drawing.Criteria))
                    {
                        row.Message = "Thiếu tiêu chí chấm hoặc điểm tối đa của câu hỏi.";
                        continue;
                    }

                    if (!images.TryGetValue((attempt.Id, answer.QuestionId), out var image) ||
                        image.StudentId != attempt.StudentId || !string.IsNullOrWhiteSpace(image.CaptureError))
                        continue;
                    try
                    {
                        var bytes = string.IsNullOrWhiteSpace(image.DrawingFileId)
                            ? await _db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == image.Id)
                                .Select(a => a.Content).FirstOrDefaultAsync()
                            : await _practiceService.DownloadDrawingAsync(image.DrawingFileId);
                        if (ExamPracticeRules.IsPng(bytes))
                            drawing.Image = ResizePng(bytes);
                    }
                    catch (Exception ex) when (!string.IsNullOrWhiteSpace(image.DrawingFileId) && !(ex is OperationCanceledException))
                    {
                        row.Message = "Không đọc được ảnh từ Google Drive.";
                    }
                }
            }
            return model_Result<GeminiGradingPreview>.Success(await GradeDrawingsAsync(drawings));
        }

        internal async Task<List<ExamAttempt>> LoadAfterExpirySweepAsync(int examId, UserSessionModel teacher,
            Func<Task<List<ExamAttempt>>> loadFinalizedAttempts)
        {
            await _finalizeExpired(examId, teacher);
            return await loadFinalizedAttempts();
        }

        internal async Task<GeminiGradingPreview> GradeDrawingsAsync(IReadOnlyList<GeminiDrawing> drawings)
        {
            var preview = new GeminiGradingPreview { Rows = drawings.Select(d => d.Row).ToList() };
            var remaining = drawings.Where(d => d.Image != null).ToList();
            foreach (var drawing in drawings.Where(d => d.Image == null))
                drawing.Row.Message = drawing.Row.Message ?? "Không có ảnh PNG hợp lệ; giữ bài ở trạng thái chờ.";
            if (remaining.Count == 0)
                return preview;

            int batchSize = Math.Min(FallbackBatchSize, Math.Max(1, remaining.Count / 2));
            var result = await CallWithBackoffAsync(remaining);
            remaining = MatchSuggestions(remaining, result);
            if (Stop(result, preview))
            {
                MarkPending(remaining, preview);
                return preview;
            }

            var fallback = new LinkedList<List<GeminiDrawing>>();
            for (int offset = 0; offset < remaining.Count; offset += batchSize)
                fallback.AddLast(remaining.Skip(offset).Take(batchSize).ToList());
            while (fallback.First != null)
            {
                var batch = fallback.First.Value;
                fallback.RemoveFirst();
                await _delay(BatchDelay);
                result = await CallWithBackoffAsync(batch);
                var missing = MatchSuggestions(batch, result);
                if (Stop(result, preview))
                {
                    MarkPending(missing.Concat(fallback.SelectMany(next => next)), preview);
                    break;
                }
                if (result.Status == GeminiBatchStatus.PayloadTooLarge && missing.Count > 1)
                {
                    int middle = missing.Count / 2;
                    fallback.AddFirst(missing.Skip(middle).ToList());
                    fallback.AddFirst(missing.Take(middle).ToList());
                    continue;
                }
                MarkPending(missing, preview);
            }
            return preview;
        }

        private async Task<GeminiBatchResult> CallWithBackoffAsync(IReadOnlyList<GeminiDrawing> drawings)
        {
            var result = await _gemini.GradeAsync(drawings);
            for (int retry = 0; result.Status == GeminiBatchStatus.RateLimited && retry < 2; retry++)
            {
                var backoff = TimeSpan.FromSeconds(4 * (retry + 1));
                if (result.RetryAfter > MaxQuotaWait)
                    break;
                await _delay(result.RetryAfter > backoff ? result.RetryAfter.Value : backoff);
                result = await _gemini.GradeAsync(drawings);
            }
            return result;
        }

        private static List<GeminiDrawing> MatchSuggestions(IReadOnlyList<GeminiDrawing> batch, GeminiBatchResult result)
        {
            var byName = (result.Results ?? new List<GeminiGradeSuggestion>()).Where(r => !string.IsNullOrEmpty(r.FileName))
                .ToLookup(r => r.FileName, StringComparer.Ordinal);
            var missing = new List<GeminiDrawing>();
            foreach (var drawing in batch)
            {
                var candidates = byName[drawing.Row.FileName];
                var grade = candidates.Count() == 1 ? candidates.First() : null;
                if (grade == null || GradeError(grade.Score, grade.Feedback, drawing.Row.MaxScore) != null)
                {
                    missing.Add(drawing);
                    continue;
                }
                drawing.Row.Score = grade.Score;
                drawing.Row.Feedback = grade.Feedback;
            }
            return missing;
        }

        private static bool Stop(GeminiBatchResult result, GeminiGradingPreview preview)
        {
            preview.QuotaExhausted = result.Status == GeminiBatchStatus.RateLimited;
            preview.ServiceUnavailable = result.Status == GeminiBatchStatus.Unavailable;
            return preview.QuotaExhausted || preview.ServiceUnavailable;
        }

        private static void MarkPending(IEnumerable<GeminiDrawing> drawings, GeminiGradingPreview preview)
        {
            foreach (var drawing in drawings)
                drawing.Row.Message = preview.QuotaExhausted ? "Gemini đã hết hạn mức; bài chưa được chấm."
                    : preview.ServiceUnavailable ? "Không kết nối được Gemini với cấu hình hiện tại."
                    : "Gemini không trả kết quả hợp lệ cho ảnh này; bài chưa được chấm.";
        }

        internal async Task<model_Result<GeminiApplyResult>> ApplyAsync(int examId, int classId,
            GeminiApprovedGrade[] grades, UserSessionModel teacher)
        {
            if (grades == null || grades.Length == 0 || grades.Length > ExamPracticeGradeWorkbook.MaxRows ||
                grades.Any(g => g == null) || grades.GroupBy(g => (g.AttemptId, g.QuestionId)).Any(g => g.Count() > 1))
                return model_Result<GeminiApplyResult>.Fail("Danh sách điểm không hợp lệ, bị trùng hoặc vượt quá 1.000 dòng.");

            var result = new GeminiApplyResult();
            using (var transaction = _db.Database.BeginTransaction())
            {
                var selection = await WritableSelections(_db.Exams.AsNoTracking(), _db.TeacherClassAssignments.AsNoTracking(),
                    teacher, examId, classId, new AccessScopeService(_db).GetEffectiveTeacherSubjectId(teacher)).FirstOrDefaultAsync();
                if (selection == null)
                    return model_Result<GeminiApplyResult>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này.");

                var latest = LatestAttempts(examId, classId, selection.SchoolId);
                var requested = grades.Select(g => g.AttemptId).Distinct().ToList();
                var ids = await latest.Where(a => requested.Contains(a.Id)).Select(a => a.Id).OrderBy(id => id).ToListAsync();
                foreach (int id in ids)
                    await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", id).ToListAsync();

                var attempts = (await latest.Where(a => ids.Contains(a.Id)).Include(a => a.Answers.Select(x => x.Question))
                    .ToListAsync()).ToDictionary(a => a.Id);
                var artifacts = (await _db.ExamPracticeArtifacts.AsNoTracking()
                    .Where(a => ids.Contains(a.AttemptId) && a.SchoolId == selection.SchoolId && a.AppType == WorkspaceAppType.DrawIO)
                    .Select(a => new { a.AttemptId, a.QuestionId, a.StudentId, a.CaptureError, a.ContentType,
                        HasContent = a.Content != null || (a.DrawingFileId != null && a.DrawingFileId != "") })
                    .ToListAsync()).ToDictionary(a => (a.AttemptId, a.QuestionId));

                foreach (var grade in grades)
                {
                    var applied = new GeminiApplyRow { AttemptId = grade.AttemptId, QuestionId = grade.QuestionId };
                    result.Rows.Add(applied);
                    if (!attempts.TryGetValue(grade.AttemptId, out var attempt))
                    {
                        applied.Message = "Lượt thi không còn là lượt nộp mới nhất hoặc không thuộc phạm vi chấm.";
                        continue;
                    }
                    var answer = attempt.Answers.FirstOrDefault(a => a.QuestionId == grade.QuestionId);
                    if (!IsEligibleAnswer(answer, false) ||
                        !artifacts.TryGetValue((grade.AttemptId, grade.QuestionId), out var artifact) ||
                        artifact.StudentId != attempt.StudentId || !artifact.HasContent || artifact.ContentType != "image/png" ||
                        !string.IsNullOrWhiteSpace(artifact.CaptureError))
                    {
                        applied.Message = "Không tìm thấy ảnh draw.io hợp lệ để lưu điểm.";
                        continue;
                    }
                    if (!string.Equals(grade.GradeVersion, GradeVersion(answer), StringComparison.Ordinal))
                    {
                        applied.Message = "Điểm đã thay đổi từ lúc xem trước. Hãy tải lại kết quả chấm.";
                        continue;
                    }
                    applied.Message = GradeError(grade.Score, grade.Feedback, answer.MaxScoreAtStart);
                    if (applied.Message != null)
                        continue;
                    applied.Message = ExamWorkflowService.TryApplyPracticeGrade(attempt, answer, new ExamPracticeArtifactSummary
                    {
                        AppType = WorkspaceAppType.DrawIO,
                        HasContent = artifact.HasContent,
                        ContentType = artifact.ContentType,
                        CaptureError = artifact.CaptureError
                    }, new PracticeGradeInputModel
                    {
                        AttemptId = grade.AttemptId, QuestionId = grade.QuestionId,
                        Score = grade.Score.Value, TeacherFeedback = grade.Feedback
                    }, teacher.UserId, DateTime.Now);
                    if (applied.Message == null)
                        result.AppliedCount++;
                }
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
            return model_Result<GeminiApplyResult>.Success(result);
        }

        internal Task<ExamDrawingZipService.Selection> GetSelectionAsync(int examId, int classId, UserSessionModel teacher) =>
            ExamDrawingZipService.AuthorizedSelections(_db.Exams.AsNoTracking(), _db.TeacherClassAssignments.AsNoTracking(),
                teacher, examId, classId).FirstOrDefaultAsync();

        internal static IQueryable<ExamDrawingZipService.Selection> WritableSelections(IQueryable<Exam> exams,
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, int examId, int classId, int primarySubjectId)
        {
            var writable = AccessScopeService.TeachingAssignments(assignments, teacher, primarySubjectId, includeArchivedClasses: true);
            var writableExams = exams.Where(exam => writable.Any(a => a.ClassId == classId && a.SubjectId == exam.SubjectId));
            return ExamDrawingZipService.AuthorizedSelections(writableExams, assignments, teacher, examId, classId);
        }

        private IQueryable<ExamAttempt> LatestAttempts(int examId, int classId, int schoolId)
        {
            var selected = ExamDrawingZipService.SelectedAttempts(_db.ExamAttempts, schoolId, examId, classId);
            return selected.Where(a => !selected.Any(b => b.StudentId == a.StudentId &&
                (b.SubmitTime > a.SubmitTime || (b.SubmitTime.HasValue && !a.SubmitTime.HasValue) ||
                 ((b.SubmitTime == a.SubmitTime || (!b.SubmitTime.HasValue && !a.SubmitTime.HasValue)) && b.Id > a.Id))));
        }

        internal static bool IsEligibleAnswer(ExamAttemptAnswer answer, bool onlyUngraded) =>
            answer != null && answer.RequiresManualGrading && (!onlyUngraded || !answer.ManualGradedAt.HasValue) &&
            (answer.QuestionTypeAtStart ?? answer.Question?.QuestionType) == QuestionType.CloudPractice &&
            CloudPracticeQuestionHelper.TryReadOptions(answer.QuestionTypeAtStart.HasValue ? answer.OptionsJsonAtStart :
                answer.Question?.OptionsJson, out var options) && options.AppType == WorkspaceAppType.DrawIO;

        internal static string Criteria(ExamAttemptAnswer answer, string customCriteria)
        {
            string json = answer.QuestionTypeAtStart.HasValue ? answer.AnswerKeyJsonAtStart : answer.Question?.AnswerKeyJson;
            string rubric = null;
            try
            {
                rubric = JsonConvert.DeserializeObject<CloudPracticeAnswerKeyPayload>(json ?? string.Empty)?.Rubric?.Trim();
            }
            catch (JsonException) { }
            return string.Join("\n", new[] { rubric, customCriteria }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        private static string GradeVersion(ExamAttemptAnswer answer) =>
            answer.ManualGradedAt?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "pending";

        internal static string GradeError(decimal? score, string feedback, decimal? maxScore)
        {
            if (!score.HasValue)
                return "Cần nhập điểm hợp lệ.";
            if (feedback?.Length > ExamPracticeGradeWorkbook.MaxFeedbackLength)
                return "Nhận xét không được vượt quá 2.000 ký tự.";
            return ExamPracticeRules.ValidateManualScore(score.Value, maxScore);
        }

        internal static byte[] ResizePng(byte[] content)
        {
            const int maxSide = 1024;
            if (content.Length < 24)
                return content;
            long sourceWidth = PngDimension(content, 16);
            long sourceHeight = PngDimension(content, 20);
            if (sourceWidth > 16384 || sourceHeight > 16384 || sourceWidth * sourceHeight > 32_000_000)
                return content;
            try
            {
                using (var input = new MemoryStream(content))
                using (var image = Image.FromStream(input))
                {
                    int side = Math.Max(image.Width, image.Height);
                    if (side <= maxSide)
                        return content;
                    int width = Math.Max(1, (int)(image.Width * (double)maxSide / side));
                    int height = Math.Max(1, (int)(image.Height * (double)maxSide / side));
                    using (var resized = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                    using (var graphics = Graphics.FromImage(resized))
                    using (var output = new MemoryStream())
                    {
                        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        graphics.DrawImage(image, 0, 0, width, height);
                        resized.Save(output, ImageFormat.Png);
                        return output.ToArray();
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is ExternalException ||
                ex is OutOfMemoryException || ex is TypeInitializationException || ex is DllNotFoundException)
            {
                return content;
            }
        }

        private static long PngDimension(byte[] content, int offset) =>
            ((long)content[offset] << 24) | ((long)content[offset + 1] << 16) | ((long)content[offset + 2] << 8) | content[offset + 3];
    }

    internal sealed class GeminiDrawing
    {
        internal GeminiGradingRow Row { get; set; }
        internal string Criteria { get; set; }
        internal byte[] Image { get; set; }
    }

    internal sealed class GeminiGradingPreview
    {
        public List<GeminiGradingRow> Rows { get; set; }
        public bool QuotaExhausted { get; set; }
        public bool ServiceUnavailable { get; set; }
    }

    internal sealed class GeminiGradingRow
    {
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public string StudentName { get; set; }
        public string FileName { get; set; }
        public decimal? MaxScore { get; set; }
        public decimal? CurrentScore { get; set; }
        public bool IsOverwrite => CurrentScore.HasValue;
        public string GradeVersion { get; set; }
        public decimal? Score { get; set; }
        public string Feedback { get; set; }
        public string Message { get; set; }
    }

    internal sealed class GeminiApprovedGrade
    {
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public string GradeVersion { get; set; }
        public decimal? Score { get; set; }
        public string Feedback { get; set; }
    }

    internal sealed class GeminiApplyResult
    {
        public int AppliedCount { get; set; }
        public List<GeminiApplyRow> Rows { get; } = new List<GeminiApplyRow>();
    }

    internal sealed class GeminiApplyRow
    {
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public string Message { get; set; }
    }
}
