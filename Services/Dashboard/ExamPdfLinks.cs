using itexam_v2.Models.Dashboard;
using System.Collections.Generic;
using System.Linq;

namespace itexam_v2.Services.Dashboard
{
    /// <summary>
    /// Đánh số câu thực hành Docs/Sheets/Slides giống trang kết quả: câu thứ N theo thứ tự tạo câu trả lời của lượt thi.
    /// </summary>
    public static class ExamPdfLinks
    {
        public static Dictionary<int, List<ExamPdfLinkItem>> Build(
            IEnumerable<(int AttemptId, int AnswerId, int QuestionId)> answers,
            IEnumerable<(int AttemptId, int QuestionId, bool Available)> practiceArtifacts)
        {
            var pdfByAttempt = practiceArtifacts
                .GroupBy(a => a.AttemptId)
                .ToDictionary(g => g.Key, g => g.GroupBy(a => a.QuestionId).ToDictionary(q => q.Key, q => q.Any(a => a.Available)));

            var result = new Dictionary<int, List<ExamPdfLinkItem>>();
            foreach (var attempt in answers.GroupBy(a => a.AttemptId))
            {
                if (!pdfByAttempt.TryGetValue(attempt.Key, out var pdfQuestions))
                    continue;

                var links = attempt.OrderBy(a => a.AnswerId)
                    .Select((a, index) => new { a.QuestionId, DisplayOrder = index + 1 })
                    .Where(l => pdfQuestions.ContainsKey(l.QuestionId))
                    .Select(l => new ExamPdfLinkItem
                    {
                        QuestionId = l.QuestionId,
                        DisplayOrder = l.DisplayOrder,
                        Available = pdfQuestions[l.QuestionId]
                    })
                    .ToList();
                if (links.Count > 0)
                    result[attempt.Key] = links;
            }
            return result;
        }
    }
}
