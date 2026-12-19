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
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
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
        private static readonly TimeSpan ExportBudget = TimeSpan.FromSeconds(75);
        private const string TimeLimitMessage = "Đã hết thời gian chấm của lượt này; bài vẫn chờ chấm.";
        private readonly ItExamDbContext _db;
        private readonly IExamPracticeService _practiceService;
        private readonly IGeminiGradingClient _gemini;
        private readonly Func<int, UserSessionModel, CancellationToken, Task<int>> _finalizeExpired;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly GoogleDriveStorageProvider _drive;

        internal ExamGeminiDrawioGradingService(ItExamDbContext db, IExamPracticeService practiceService,
            IGeminiGradingClient gemini, Func<int, UserSessionModel, CancellationToken, Task<int>> finalizeExpired,
            Func<TimeSpan, CancellationToken, Task> delay = null,
            GoogleDriveStorageProvider drive = null)
        {
            _db = db;
            _practiceService = practiceService;
            _gemini = gemini;
            _finalizeExpired = finalizeExpired;
            _delay = delay ?? Task.Delay;
            _drive = drive;
        }

        internal async Task<model_Result<GeminiGradingPreview>> GradeAsync(int examId, int classId, bool onlyUngraded,
            string customCriteria, UserSessionModel teacher, SheetsGradingWorkbook gradingFile = null, int? questionId = null,
            CancellationToken token = default, ISet<(int AttemptId, int QuestionId)> targets = null)
        {
            using (var exports = gradingFile == null && onlyUngraded ? null : CancellationTokenSource.CreateLinkedTokenSource(token))
                return await GradeCoreAsync(examId, classId, onlyUngraded, customCriteria, teacher, gradingFile, questionId,
                    exports, token, targets);
        }

        private async Task<model_Result<GeminiGradingPreview>> GradeCoreAsync(int examId, int classId, bool onlyUngraded,
            string customCriteria, UserSessionModel teacher, SheetsGradingWorkbook gradingFile, int? questionId,
            CancellationTokenSource exports, CancellationToken token, ISet<(int AttemptId, int QuestionId)> targets)
        {
            bool sheets = gradingFile != null;
            if (sheets && !questionId.HasValue)
                return model_Result<GeminiGradingPreview>.Fail("Vui lòng chọn câu hỏi Excel/Sheets cần chấm.");
            if (!_gemini.Configured)
                return model_Result<GeminiGradingPreview>.Fail("Gemini chưa được cấu hình trên máy chủ.");
            customCriteria = customCriteria?.Trim();
            if (customCriteria?.Length > MaxCriteriaLength)
                return model_Result<GeminiGradingPreview>.Fail("Tiêu chí bổ sung không được vượt quá 4.000 ký tự.");

            var selection = await GetSelectionAsync(examId, classId, teacher, sheets, token);
            if (selection == null)
                return model_Result<GeminiGradingPreview>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này.");

            var attempts = await LoadAfterExpirySweepAsync(examId, teacher, () =>
                LatestAttempts(examId, classId, selection.SchoolId).AsNoTracking()
                    .Include(a => a.Student).Include(a => a.Answers.Select(x => x.Question)).ToListAsync(token), token);
            if (targets != null)
            {
                var attemptIds = new HashSet<int>(targets.Select(key => key.AttemptId));
                attempts.RemoveAll(attempt => !attemptIds.Contains(attempt.Id));
            }
            var ids = attempts.Select(a => a.Id).ToList();
            var app = sheets ? WorkspaceAppType.GoogleSheets : WorkspaceAppType.DrawIO;
            var artifacts = await _db.ExamPracticeArtifacts.AsNoTracking()
                .Where(a => ids.Contains(a.AttemptId) && a.SchoolId == selection.SchoolId && a.AppType == app &&
                    (!questionId.HasValue || a.QuestionId == questionId))
                .Select(a => new { a.Id, a.AttemptId, a.QuestionId, a.StudentId, a.DrawingFileId, a.CaptureError,
                    a.CloudFileId, a.PermissionId, a.DriveLockedAt, a.DriveVerificationCutoff, a.DriveVerifiedAtUtc, a.DriveVerifiedRevisionId })
                .ToListAsync(token);
            var images = artifacts.ToDictionary(a => (a.AttemptId, a.QuestionId));
            var drawings = new List<GeminiDrawing>();
            exports?.CancelAfter(ExportBudget);
            var exportToken = exports?.Token ?? token;
            foreach (var attempt in attempts.OrderBy(a => a.Student.FullName).ThenBy(a => a.Id))
            {
                foreach (var answer in attempt.Answers.OrderBy(a => a.Id).Where(a =>
                    IsEligibleAnswer(a, onlyUngraded, app, questionId) && (targets == null || targets.Contains((attempt.Id, a.QuestionId)))))
                {
                    token.ThrowIfCancellationRequested();
                    var row = new GeminiGradingRow
                    {
                        AttemptId = attempt.Id,
                        QuestionId = answer.QuestionId,
                        StudentName = attempt.Student.FullName,
                        FileName = sheets ? Guid.NewGuid().ToString("N") :
                            ExamPracticeGradeWorkbook.BuildSubmissionFileName(attempt.Id, attempt.Student.FullName, answer.QuestionId) + ".png",
                        MaxScore = answer.MaxScoreAtStart,
                        CurrentScore = answer.ManualGradedAt.HasValue ? (decimal?)answer.EarnedScore : null,
                        GradeVersion = GradeVersion(answer)
                    };
                    var drawing = new GeminiDrawing { Row = row, Criteria = sheets ? null : Criteria(answer, customCriteria) };
                    drawings.Add(drawing);
                    if (!row.MaxScore.HasValue || (!sheets && string.IsNullOrWhiteSpace(drawing.Criteria)))
                    {
                        row.Message = "Thiếu tiêu chí chấm hoặc điểm tối đa của câu hỏi.";
                        continue;
                    }

                    if (!images.TryGetValue((attempt.Id, answer.QuestionId), out var image) ||
                        image.StudentId != attempt.StudentId || !string.IsNullOrWhiteSpace(image.CaptureError))
                        continue;
                    if (sheets)
                    {
                        if (!HasLockedSheet(image.CloudFileId, image.PermissionId, image.DriveLockedAt,
                            image.DriveVerificationCutoff, image.DriveVerifiedAtUtc, image.DriveVerifiedRevisionId, image.CaptureError))
                            continue;
                        try
                        {
                            exportToken.ThrowIfCancellationRequested();
                            using (var stream = await _drive.ExportLockedPracticeAsync(image.CloudFileId, image.PermissionId,
                                SheetsGradingWorkbook.MimeType, image.DriveVerificationCutoff.Value, image.DriveVerifiedRevisionId, exportToken))
                            {
                                PrepareSheetsEvidence(drawing, stream, gradingFile);
                            }
                            row.GradeVersion = SheetGradeVersion(answer, image.DriveVerifiedRevisionId, image.DriveVerifiedAtUtc.Value);
                        }
                        catch (OperationCanceledException) when (exportToken.IsCancellationRequested && !token.IsCancellationRequested)
                        {
                            MarkDeadlineDeferred(row);
                        }
                        catch (InvalidDataException ex) { row.Message = ex.Message; }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            row.Message = "Không đọc được bản Sheets đã khóa và xác minh từ Google Drive.";
                        }
                        continue;
                    }
                    try
                    {
                        exportToken.ThrowIfCancellationRequested();
                        var bytes = string.IsNullOrWhiteSpace(image.DrawingFileId)
                            ? await _db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == image.Id)
                                .Select(a => a.Content).FirstOrDefaultAsync(exportToken)
                            : exports != null && _drive != null
                                ? await _drive.DownloadPrivateImageAsync(image.DrawingFileId, exportToken)
                                : await _practiceService.DownloadDrawingAsync(image.DrawingFileId);
                        if (ExamPracticeRules.IsPng(bytes))
                            drawing.Image = ResizePng(bytes);
                    }
                    catch (OperationCanceledException) when (exportToken.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        MarkDeadlineDeferred(row);
                    }
                    catch (Exception ex) when (!string.IsNullOrWhiteSpace(image.DrawingFileId) && !(ex is OperationCanceledException))
                    {
                        row.Message = "Không đọc được ảnh từ Google Drive.";
                    }
                }
            }
            return model_Result<GeminiGradingPreview>.Success(await GradeDrawingsAsync(drawings, sheets, token,
                regrade: !onlyUngraded, continuing: targets != null));
        }

        internal static void PrepareSheetsEvidence(GeminiDrawing drawing, Stream submission, SheetsGradingWorkbook gradingFile)
        {
            drawing.Evidence = SheetsGradingWorkbook.ReadSubmission(submission).DifferenceFrom(gradingFile, out bool truncated);
            drawing.Criteria = gradingFile.Requirements;
            if (truncated)
                drawing.Row.Message = "Chỉ gửi được một phần thay đổi. Hãy đối chiếu bài làm trước khi duyệt điểm.";
        }

        internal async Task<List<ExamAttempt>> LoadAfterExpirySweepAsync(int examId, UserSessionModel teacher,
            Func<Task<List<ExamAttempt>>> loadFinalizedAttempts, CancellationToken token = default)
        {
            await _finalizeExpired(examId, teacher, token);
            token.ThrowIfCancellationRequested();
            return await loadFinalizedAttempts();
        }

        internal async Task<GeminiGradingPreview> GradeDrawingsAsync(IReadOnlyList<GeminiDrawing> drawings, bool sheets = false,
            CancellationToken token = default, TimeSpan? sheetsBudget = null, bool regrade = false, bool continuing = false)
        {
            token.ThrowIfCancellationRequested();
            var preview = new GeminiGradingPreview { Rows = drawings.Select(d => d.Row).ToList() };
            bool Ready(GeminiDrawing d) => sheets ? d.Evidence != null : d.Image != null;
            var remaining = drawings.Where(Ready).ToList();
            foreach (var drawing in drawings.Where(d => !Ready(d)))
                drawing.Row.Message = drawing.Row.Message ?? (sheets ? "Không có bản Sheets đã khóa, xác minh đúng hạn; bài vẫn chờ chấm."
                    : "Không có ảnh PNG hợp lệ; giữ bài ở trạng thái chờ.");
            if (remaining.Count == 0)
                return preview;
            var openRouter = _gemini as OpenRouterHttpClient;
            if (sheets || regrade || openRouter != null)
            {
                var requestTimeout = openRouter?.RequestTimeout ?? GeminiHttpClient.RequestTimeout;
                var budget = sheetsBudget ?? TimeSpan.FromTicks(3 * requestTimeout.Ticks) + TimeSpan.FromSeconds(15);
                await GradeBoundedBatchesAsync(remaining, preview, sheets, budget, token, regrade,
                    continuing ? 1 : FallbackBatchSize);
                return preview;
            }

            int batchSize = Math.Min(FallbackBatchSize, Math.Max(1, remaining.Count / 2));
            var result = await CallWithBackoffAsync(remaining, token);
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
                await _delay(BatchDelay, token);
                result = await CallWithBackoffAsync(batch, token);
                var missing = MatchSuggestions(batch, result);
                if (Stop(result, preview))
                {
                    MarkPending(missing.Concat(fallback.SelectMany(next => next)), preview);
                    break;
                }
                if ((result.Status == GeminiBatchStatus.PayloadTooLarge || result.Status == GeminiBatchStatus.OutputTruncated) && missing.Count > 1)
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

        private async Task GradeBoundedBatchesAsync(List<GeminiDrawing> drawings, GeminiGradingPreview preview,
            bool sheets, TimeSpan budget, CancellationToken token, bool regrade, int batchSize)
        {
            var batches = new LinkedList<List<GeminiDrawing>>();
            var retriedDrawings = !sheets && !regrade ? new HashSet<GeminiDrawing>() : null;
            for (int offset = 0; offset < drawings.Count; offset += batchSize)
                batches.AddLast(drawings.Skip(offset).Take(batchSize).ToList());
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(budget);
                try
                {
                    while (batches.First != null)
                    {
                        var batch = batches.First.Value;
                        var result = await CallWithBackoffAsync(batch, deadline.Token, sheets ? TimeSpan.FromSeconds(8) : MaxQuotaWait);
                        batches.RemoveFirst();
                        var missing = MatchSuggestions(batch, result);
                        if (result.Status == GeminiBatchStatus.InvalidRequest)
                        {
                            foreach (var drawing in missing.Concat(batches.SelectMany(next => next)))
                                drawing.Row.Message = "Gemini từ chối cấu hình yêu cầu; bài vẫn chờ chấm.";
                            return;
                        }
                        if (Stop(result, preview))
                        {
                            var pending = missing.Concat(batches.SelectMany(next => next));
                            if (regrade && preview.QuotaExhausted)
                                foreach (var drawing in pending)
                                    drawing.Row.RegradeDeferred = true;
                            MarkPending(pending, preview, sheets);
                            return;
                        }
                        if (missing.Count > 1 && (result.Status == GeminiBatchStatus.OutputTruncated ||
                            result.Status == GeminiBatchStatus.PayloadTooLarge || result.Status == GeminiBatchStatus.RequestTimedOut))
                        {
                            int middle = missing.Count / 2;
                            batches.AddFirst(missing.Skip(middle).ToList());
                            batches.AddFirst(missing.Take(middle).ToList());
                            continue;
                        }
                        if (result.Status == GeminiBatchStatus.RequestTimedOut)
                        {
                            foreach (var drawing in missing)
                            {
                                drawing.Row.RegradeDeferred = regrade;
                                drawing.Row.Message = "Gemini quá thời gian phản hồi cho nhóm này; bài vẫn chờ chấm.";
                            }
                            continue;
                        }
                        if (retriedDrawings != null && result.Status == GeminiBatchStatus.Success &&
                            missing.Count > 0 && missing.Count < batch.Count)
                        {
                            var retry = missing.Where(retriedDrawings.Add).ToList();
                            if (retry.Count > 0)
                            {
                                batches.AddLast(retry);
                                MarkPending(missing.Except(retry), preview);
                                continue;
                            }
                        }
                        if (sheets && missing.Count > 0)
                            System.Diagnostics.Trace.TraceWarning("Gemini Sheets: {0} of {1} rows have no valid suggestion ({2}).",
                                missing.Count, batch.Count, result.Status);
                        MarkPending(missing, preview, sheets);
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    foreach (var drawing in batches.SelectMany(batch => batch))
                        MarkDeadlineDeferred(drawing.Row);
                }
            }
        }

        private static void MarkDeadlineDeferred(GeminiGradingRow row)
        {
            row.RegradeDeferred = true;
            row.Message = TimeLimitMessage;
        }

        private async Task<GeminiBatchResult> CallWithBackoffAsync(IReadOnlyList<GeminiDrawing> drawings, CancellationToken token,
            TimeSpan? quotaWait = null)
        {
            token.ThrowIfCancellationRequested();
            var result = await _gemini.GradeAsync(drawings, token);
            token.ThrowIfCancellationRequested();
            for (int retry = 0; result.Status == GeminiBatchStatus.RateLimited && retry < 2; retry++)
            {
                var backoff = TimeSpan.FromSeconds(4 * (retry + 1));
                if (result.RetryAfter > (quotaWait ?? MaxQuotaWait))
                    break;
                await _delay(result.RetryAfter > backoff ? result.RetryAfter.Value : backoff, token);
                token.ThrowIfCancellationRequested();
                result = await _gemini.GradeAsync(drawings, token);
                token.ThrowIfCancellationRequested();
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
                var score = grade?.Score;
                var maxScore = drawing.Row.MaxScore;
                if (!score.HasValue || !maxScore.HasValue || score.Value < 0 || score.Value > maxScore.Value)
                {
                    missing.Add(drawing);
                    continue;
                }
                decimal rounded = decimal.Round(score.Value, ExamPracticeRules.ManualScoreDecimalPlaces);
                if (GradeError(rounded, grade.Feedback, maxScore) != null)
                {
                    missing.Add(drawing);
                    continue;
                }
                drawing.Row.Score = rounded;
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

        private static void MarkPending(IEnumerable<GeminiDrawing> drawings, GeminiGradingPreview preview, bool sheets = false)
        {
            foreach (var drawing in drawings)
                drawing.Row.Message = preview.QuotaExhausted ? "Gemini đã hết hạn mức; bài chưa được chấm."
                    : preview.ServiceUnavailable ? "Không kết nối được Gemini với cấu hình hiện tại."
                    : sheets ? "Gemini không trả kết quả hợp lệ cho bài Sheets này; bài vẫn chờ chấm."
                    : "Gemini không trả kết quả hợp lệ cho ảnh này; bài chưa được chấm.";
        }

        internal static bool WerePreviewed(GeminiGradingPreview preview, GeminiApprovedGrade[] grades)
        {
            var previewed = preview.Rows.Where(row => row.Score.HasValue && !row.Saved)
                .ToDictionary(row => (row.AttemptId, row.QuestionId), row => row.GradeVersion);
            return grades != null && grades.All(g => g != null && previewed.TryGetValue((g.AttemptId, g.QuestionId), out var version) &&
                string.Equals(version, g.GradeVersion, StringComparison.Ordinal));
        }

        internal async Task<model_Result<GeminiApplyResult>> ApplyAsync(int examId, int classId,
            GeminiApprovedGrade[] grades, UserSessionModel teacher, bool sheets = false)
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
                var app = sheets ? WorkspaceAppType.GoogleSheets : WorkspaceAppType.DrawIO;
                var artifacts = (await _db.ExamPracticeArtifacts.AsNoTracking()
                    .Where(a => ids.Contains(a.AttemptId) && a.SchoolId == selection.SchoolId && a.AppType == app)
                    .Select(a => new { a.AttemptId, a.QuestionId, a.StudentId, a.CaptureError, a.ContentType,
                        a.CloudFileId, a.PermissionId, a.DriveLockedAt, a.DriveVerificationCutoff, a.DriveVerifiedAtUtc, a.DriveVerifiedRevisionId,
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
                    if (!IsEligibleAnswer(answer, false, app) ||
                        !artifacts.TryGetValue((grade.AttemptId, grade.QuestionId), out var artifact) ||
                        artifact.StudentId != attempt.StudentId || (sheets
                            ? !HasLockedSheet(artifact.CloudFileId, artifact.PermissionId, artifact.DriveLockedAt,
                                artifact.DriveVerificationCutoff, artifact.DriveVerifiedAtUtc, artifact.DriveVerifiedRevisionId, artifact.CaptureError)
                            : !artifact.HasContent || artifact.ContentType != "image/png" || !string.IsNullOrWhiteSpace(artifact.CaptureError)))
                    {
                        applied.Message = sheets ? "Không tìm thấy bản Sheets đã khóa và xác minh để lưu điểm."
                            : "Không tìm thấy ảnh draw.io hợp lệ để lưu điểm.";
                        continue;
                    }
                    string version = sheets ? SheetGradeVersion(answer, artifact.DriveVerifiedRevisionId, artifact.DriveVerifiedAtUtc.Value)
                        : GradeVersion(answer);
                    applied.Message = TryApplyPreviewedGrade(attempt, answer, new ExamPracticeArtifactSummary
                    {
                        AppType = app,
                        HasDriveFile = sheets,
                        HasPrivateDriveFile = sheets,
                        DriveLockedAt = artifact.DriveLockedAt,
                        DriveVerifiedAtUtc = artifact.DriveVerifiedAtUtc,
                        HasContent = artifact.HasContent,
                        ContentType = artifact.ContentType,
                        CaptureError = artifact.CaptureError
                    }, version, grade, teacher.UserId, DateTime.Now);
                    if (applied.Message == null)
                        result.AppliedCount++;
                }
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
            return model_Result<GeminiApplyResult>.Success(result);
        }

        internal static string TryApplyPreviewedGrade(ExamAttempt attempt, ExamAttemptAnswer answer,
            ExamPracticeArtifactSummary artifact, string version, GeminiApprovedGrade grade, int teacherId, DateTime now)
        {
            if (!string.Equals(grade.GradeVersion, version, StringComparison.Ordinal))
                return "Điểm hoặc bài làm đã thay đổi từ lúc xem trước. Hãy chạy lại lượt chấm.";
            string error = GradeError(grade.Score, grade.Feedback, answer.MaxScoreAtStart);
            return error ?? ExamWorkflowService.TryApplyPracticeGrade(attempt, answer, artifact, new PracticeGradeInputModel
            {
                AttemptId = grade.AttemptId, QuestionId = grade.QuestionId,
                Score = grade.Score.Value, TeacherFeedback = grade.Feedback
            }, teacherId, now);
        }

        internal Task<ExamDrawingZipService.Selection> GetSelectionAsync(int examId, int classId, UserSessionModel teacher,
            bool sheets = false, CancellationToken token = default)
        {
            var exams = _db.Exams.AsNoTracking();
            var assignments = _db.TeacherClassAssignments.AsNoTracking();
            return (sheets ? WritableSelections(exams, assignments, teacher, examId, classId,
                new AccessScopeService(_db).GetEffectiveTeacherSubjectId(teacher))
                : ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, examId, classId)).FirstOrDefaultAsync(token);
        }

        internal static IQueryable<ExamDrawingZipService.Selection> WritableSelections(IQueryable<Exam> exams,
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, int examId, int classId, int primarySubjectId)
        {
            var writable = AccessScopeService.TeachingAssignments(assignments, teacher, primarySubjectId, includeArchivedClasses: true);
            var writableExams = exams.Where(exam => writable.Any(a => a.ClassId == classId && a.SubjectId == exam.SubjectId));
            return ExamDrawingZipService.AuthorizedSelections(writableExams, assignments, teacher, examId, classId);
        }

        private IQueryable<ExamAttempt> LatestAttempts(int examId, int classId, int schoolId) =>
            LatestAttempts(_db.ExamAttempts, examId, classId, schoolId);

        private static IQueryable<ExamAttempt> LatestAttempts(IQueryable<ExamAttempt> attempts, int examId, int classId, int schoolId)
        {
            var selected = ExamDrawingZipService.SelectedAttempts(attempts, schoolId, examId, classId);
            return selected.Where(a => !selected.Any(b => b.StudentId == a.StudentId &&
                (b.SubmitTime > a.SubmitTime || (b.SubmitTime.HasValue && !a.SubmitTime.HasValue) ||
                 ((b.SubmitTime == a.SubmitTime || (!b.SubmitTime.HasValue && !a.SubmitTime.HasValue)) && b.Id > a.Id))));
        }

        internal async Task<int[]> GetSheetsQuestionIdsAsync(int examId, int classId, int schoolId)
        {
            var options = await SheetsQuestionCandidates(_db.ExamAttempts.AsNoTracking(), examId, classId, schoolId, DateTime.Now)
                .Select(a => new { a.QuestionId, Options = a.QuestionTypeAtStart.HasValue ? a.OptionsJsonAtStart : a.Question.OptionsJson })
                .Distinct().ToListAsync();
            return options.Where(a => CloudPracticeQuestionHelper.TryReadOptions(a.Options, out var practice) &&
                    practice.AppType == WorkspaceAppType.GoogleSheets)
                .Select(a => a.QuestionId).Distinct().OrderBy(id => id).ToArray();
        }

        internal static IQueryable<ExamAttemptAnswer> SheetsQuestionCandidates(IQueryable<ExamAttempt> attempts,
            int examId, int classId, int schoolId, DateTime now)
        {
            var finalized = LatestAttempts(attempts, examId, classId, schoolId)
                .SelectMany(a => a.Answers).Where(a => a.RequiresManualGrading);
            var expired = ExamDrawingZipService.SelectedAttempts(attempts, schoolId, examId, classId,
                expiryCutoff: ExamWorkflowService.ExpirySweepCutoff(now)).SelectMany(a => a.Answers);
            return finalized.Concat(expired)
                .Where(a => (a.QuestionTypeAtStart ?? a.Question.QuestionType) == QuestionType.CloudPractice);
        }

        internal static int? SelectSheetsQuestion(int[] questionIds, int? requested) =>
            requested.HasValue ? (questionIds.Contains(requested.Value) ? requested : null)
                : (questionIds.Length == 1 ? (int?)questionIds[0] : null);

        internal static bool IsEligibleAnswer(ExamAttemptAnswer answer, bool onlyUngraded,
            WorkspaceAppType app = WorkspaceAppType.DrawIO, int? questionId = null) =>
            answer != null && answer.RequiresManualGrading && (!onlyUngraded || !answer.ManualGradedAt.HasValue) &&
            (!questionId.HasValue || answer.QuestionId == questionId.Value) &&
            (answer.QuestionTypeAtStart ?? answer.Question?.QuestionType) == QuestionType.CloudPractice &&
            PracticeOptions(answer)?.AppType == app;

        private static CloudPracticeOptionsPayload PracticeOptions(ExamAttemptAnswer answer) =>
            CloudPracticeQuestionHelper.TryReadOptions(answer.QuestionTypeAtStart.HasValue ? answer.OptionsJsonAtStart :
                answer.Question?.OptionsJson, out var options) ? options : null;

        internal static bool HasLockedSheet(string fileId, string permissionId, DateTime? lockedAt, DateTime? cutoff,
            DateTime? verifiedAtUtc, string revision, string error) => !string.IsNullOrWhiteSpace(fileId) &&
            !string.IsNullOrWhiteSpace(permissionId) && lockedAt.HasValue && cutoff.HasValue && verifiedAtUtc.HasValue &&
            !string.IsNullOrWhiteSpace(revision) && string.IsNullOrWhiteSpace(error);

        internal static string SheetGradeVersion(ExamAttemptAnswer answer, string revision, DateTime verifiedUtc) =>
            GradeVersion(answer) + ":" + revision + ":" + verifiedUtc.Ticks.ToString(CultureInfo.InvariantCulture);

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
        internal string Evidence { get; set; }
    }

    internal sealed class GeminiGradingPreview
    {
        public List<GeminiGradingRow> Rows { get; set; }
        public bool QuotaExhausted { get; set; }
        public bool ServiceUnavailable { get; set; }
        public int RegradeRemaining { get; set; }
        public string ContinuationError { get; set; }

        internal void RecordAppliedGrades(GeminiApprovedGrade[] grades, GeminiApplyResult result)
        {
            var applied = new HashSet<(int AttemptId, int QuestionId)>(result.Rows
                .Where(row => row.Message == null).Select(row => (row.AttemptId, row.QuestionId)));
            var byKey = grades.Where(grade => applied.Contains((grade.AttemptId, grade.QuestionId)))
                .ToDictionary(grade => (grade.AttemptId, grade.QuestionId));
            foreach (var row in Rows)
            {
                if (!byKey.TryGetValue((row.AttemptId, row.QuestionId), out var grade))
                    continue;
                row.Score = grade.Score;
                row.Feedback = string.IsNullOrWhiteSpace(grade.Feedback) ? null : grade.Feedback.Trim();
                row.Saved = true;
            }
        }
    }

    internal sealed class GeminiGradingRow
    {
        internal bool RegradeDeferred { get; set; }
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public string StudentName { get; set; }
        public string FileName { get; set; }
        public decimal? MaxScore { get; set; }
        public decimal? CurrentScore { get; set; }
        public bool IsOverwrite => CurrentScore.HasValue;
        public string GradeVersion { get; set; }
        public decimal? Score { get; set; }
        public bool Saved { get; internal set; }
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
