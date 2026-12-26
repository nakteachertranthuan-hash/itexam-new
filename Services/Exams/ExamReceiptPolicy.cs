using System.Collections.Generic;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;

namespace itexam_v2.Services.Exams
{
    /// <summary>
    /// Pure projection of receipt contracts. The caller remains responsible for authorization,
    /// disclosure decisions, transaction ownership and loading the permitted score data.
    /// </summary>
    internal static class ExamReceiptPolicy
    {
        internal static ExamSubmissionReceipt BuildSubmissionReceipt(ExamAttempt attempt,
            IReadOnlyCollection<decimal?> maxScores, bool allowStudentViewResult) =>
            new ExamSubmissionReceipt
            {
                AttemptId = attempt.Id,
                TotalScore = allowStudentViewResult ? (decimal?)attempt.TotalScore : null,
                MaxPossibleScore = allowStudentViewResult ? SumKnownMaximum(maxScores) : null
            };

        internal static ExamAttemptResultViewModel BuildReceiptOnly(ExamAttempt attempt, bool allowStudentViewResult) =>
            new ExamAttemptResultViewModel
            {
                AttemptId = attempt.Id,
                ExamTitle = "Biên nhận nộp bài",
                ReceiptOnly = true,
                ResultWithheld = !allowStudentViewResult,
                TotalScore = allowStudentViewResult ? attempt.TotalScore : 0m,
                SubmittedAt = attempt.SubmitTime,
                Status = attempt.Status
            };

        internal static decimal? SumKnownMaximum(IEnumerable<decimal?> scores)
        {
            decimal? total = null;
            foreach (decimal? score in scores)
            {
                if (!score.HasValue)
                    return null;
                total = total.GetValueOrDefault() + score.Value;
            }
            return total;
        }
    }
}
