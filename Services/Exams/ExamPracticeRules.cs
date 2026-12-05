using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;

namespace itexam_v2.Services.Exams
{
    /// <summary>
    /// Quy tắc dùng chung cho câu thực hành trong bài thi: cơ cấu điểm 7/3, kiểm tra ảnh PNG và tổng điểm tạm tính.
    /// </summary>
    internal static class ExamPracticeRules
    {
        internal const decimal AutoGradedTotal = 7m;
        internal const decimal PracticeTotal = 3m;
        internal const int MaxImageBytes = 5 * 1024 * 1024;
        // app.diagrams.net cấm nhúng (CSP frame-ancestors); embed.diagrams.net cho phép đặt trong iframe
        // và chạy giao thức embed: trang thi gửi sơ đồ trống khi "init" và yêu cầu xuất PNG.
        internal const string DrawIoEmbedUrl =
            "https://embed.diagrams.net/?embed=1&proto=json&spin=1&noSaveBtn=1&noExitBtn=1&saveAndExit=0&libraries=1&lang=vi";

        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        internal static bool IsPractice(QuestionType type)
        {
            return type == QuestionType.CloudPractice;
        }

        internal static decimal EffectiveScore(decimal requestedScore)
        {
            return requestedScore > 0 ? Math.Round(requestedScore, 2, MidpointRounding.AwayFromZero) : 1.0m;
        }

        /// <summary>
        /// Đề có câu thực hành (được rút vào đề) phải có đúng 7 điểm tự chấm và 3 điểm thực hành.
        /// Với ma trận, mỗi loại được rút phải cùng một mức điểm để tổng điểm mọi đề phát ra đều như nhau.
        /// Trả về null nếu hợp lệ hoặc đề không có câu thực hành.
        /// </summary>
        internal static string ValidateMixedScore(IEnumerable<(QuestionType Type, decimal Score)> picked,
            IDictionary<QuestionType, int> matrix)
        {
            var items = picked.ToList();
            decimal auto = 0m, practice = 0m;
            if (matrix == null)
            {
                if (!items.Any(item => IsPractice(item.Type)))
                    return null;
                auto = items.Where(item => !IsPractice(item.Type)).Sum(item => item.Score);
                practice = items.Where(item => IsPractice(item.Type)).Sum(item => item.Score);
            }
            else
            {
                if (!matrix.TryGetValue(QuestionType.CloudPractice, out int practiceDraw) || practiceDraw == 0)
                    return null;
                foreach (var group in items.GroupBy(item => item.Type))
                {
                    if (!matrix.TryGetValue(group.Key, out int draw) || draw == 0)
                        continue;
                    var scores = group.Select(item => item.Score).Distinct().ToList();
                    if (scores.Count > 1)
                        return "Đề có phần thực hành dùng ma trận: các câu cùng loại phải có cùng số điểm để mọi đề đều đủ 7 điểm tự chấm và 3 điểm thực hành.";
                    decimal subtotal = draw * scores[0];
                    if (IsPractice(group.Key)) practice += subtotal; else auto += subtotal;
                }
            }

            if (auto != AutoGradedTotal || practice != PracticeTotal)
                return string.Format(CultureInfo.InvariantCulture,
                    "Đề có bài thực hành phải gồm đúng 7 điểm câu tự chấm và 3 điểm thực hành (hiện tại: {0:0.##} điểm tự chấm, {1:0.##} điểm thực hành).",
                    auto, practice);
            return null;
        }

        private const int SubmissionDeadlineGraceSeconds = 30;

        /// <summary>
        /// Cho phép Google đồng bộ sau khi khóa tệp nhưng không kéo dài quá thời gian ân hạn của lượt thi.
        /// </summary>
        internal static DateTime SubmissionCutoff(DateTime? submitTime, DateTime expiresAt,
            DateTime? driveLockedAt = null, DateTime? capturedAt = null, DateTime? recordedCutoff = null)
        {
            if (recordedCutoff.HasValue)
                return recordedCutoff.Value;
            DateTime latest = expiresAt.AddSeconds(SubmissionDeadlineGraceSeconds);
            DateTime anchor = driveLockedAt ?? capturedAt ?? submitTime ?? expiresAt;
            DateTime buffered = anchor.AddSeconds(SubmissionDeadlineGraceSeconds);
            return buffered < latest ? buffered : latest;
        }

        /// <summary>
        /// Trả về cảnh báo khi không xác minh được thời điểm sửa cuối hoặc tệp bị sửa sau giờ nộp; null nếu bản thu đúng hạn.
        /// </summary>
        internal static string LateEditError(DateTime? modifiedUtc, DateTime cutoffLocal)
        {
            if (!modifiedUtc.HasValue)
                return "Không xác minh được thời điểm sửa cuối của tệp.";
            DateTime modifiedLocal = DateTime.SpecifyKind(modifiedUtc.Value, DateTimeKind.Utc).ToLocalTime();
            if (modifiedLocal <= cutoffLocal)
                return null;
            return string.Format(CultureInfo.InvariantCulture,
                "Tệp bị sửa lúc {0:HH:mm:ss dd/MM/yyyy}, sau giờ nộp {1:HH:mm:ss dd/MM/yyyy}.",
                modifiedLocal, cutoffLocal);
        }

        internal const string NoVerifiedCopyMessage =
            "Không có bản bài làm đúng giờ được xác minh nên chưa thể chấm. Điểm thực hành giữ trạng thái chờ để xử lý sự cố, không tự tính 0.";

        internal static IQueryable<ExamAttemptAnswer> PracticeAnswers(IQueryable<ExamAttemptAnswer> answers)
        {
            return answers.Where(a => a.RequiresManualGrading ||
                a.QuestionTypeAtStart == QuestionType.CloudPractice ||
                (!a.QuestionTypeAtStart.HasValue && a.Question != null && a.Question.QuestionType == QuestionType.CloudPractice));
        }

        internal static string PracticeGradeBlockReason(bool requiresManualGrading, ExamPracticeArtifactSummary artifact, decimal? maxScore)
        {
            if (!requiresManualGrading)
                return "Câu này không phải câu thực hành cần chấm tay.";
            if (artifact != null && artifact.BlocksGrading)
                return NoVerifiedCopyMessage;
            return maxScore.HasValue ? null : "Câu hỏi chưa có điểm tối đa, không thể chấm.";
        }

        /// <summary>
        /// Điều kiện lưu điểm chấm tay: đúng câu thực hành, có bản đúng giờ đã xác minh (nếu học sinh làm trên Drive) và điểm hợp lệ.
        /// </summary>
        internal static string ValidatePracticeGrade(ExamAttemptAnswer answer, ExamPracticeArtifactSummary artifact, decimal score)
        {
            return PracticeGradeBlockReason(answer?.RequiresManualGrading == true, artifact, answer?.MaxScoreAtStart)
                ?? ValidateManualScore(score, answer.MaxScoreAtStart);
        }

        internal static bool IsPng(byte[] content)
        {
            return content != null && content.Length > PngSignature.Length && content.Length <= MaxImageBytes &&
                content.Take(PngSignature.Length).SequenceEqual(PngSignature);
        }

        internal static bool IsPendingManualGrade(ExamAttemptAnswer answer)
        {
            return answer.RequiresManualGrading && !answer.ManualGradedAt.HasValue;
        }

        internal static decimal TotalScore(IEnumerable<ExamAttemptAnswer> answers)
        {
            return Math.Round(answers.Sum(answer => answer.EarnedScore), 2);
        }

        internal static string ValidateManualScore(decimal score, decimal? maxScore)
        {
            if (!maxScore.HasValue)
                return "Câu hỏi chưa có điểm tối đa, không thể chấm.";
            if (score < 0 || score > maxScore.Value)
                return string.Format(CultureInfo.InvariantCulture, "Điểm phải nằm trong khoảng 0 – {0:0.##}.", maxScore.Value);
            if (decimal.Round(score, 2) != score)
                return "Điểm chỉ được có tối đa 2 chữ số thập phân.";
            return null;
        }

        internal static CloudNativeDocType DocTypeFor(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleSheets:
                    return CloudNativeDocType.Spreadsheet;
                case WorkspaceAppType.GoogleSlides:
                    return CloudNativeDocType.Presentation;
                default:
                    return CloudNativeDocType.Document;
            }
        }

        internal static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return value.Length <= maxLength ? value : value.Substring(0, maxLength);
        }
    }
}
