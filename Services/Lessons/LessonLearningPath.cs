using System;
using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;

namespace itexam_v2.Services.Lessons
{
    public class LessonQuizOption
    {
        public string Id { get; set; }
        public string Text { get; set; }
    }

    public class LessonQuizQuestion
    {
        public string Id { get; set; }
        /// <summary>Chỉ hỗ trợ QuestionType.SingleChoice (1 - {Q1}) hoặc QuestionType.MultipleChoice (2 - {Q2}).</summary>
        public QuestionType QuestionType { get; set; } = QuestionType.SingleChoice;
        public string Content { get; set; }
        public List<LessonQuizOption> Options { get; set; } = new List<LessonQuizOption>();
        public List<string> CorrectOptionIds { get; set; } = new List<string>();
        public string Explanation { get; set; }
    }

    public class LessonQuizStudentQuestionViewModel
    {
        public string Id { get; set; }
        public int Index { get; set; }
        public QuestionType QuestionType { get; set; }
        public string Content { get; set; }
        public List<LessonQuizOption> Options { get; set; } = new List<LessonQuizOption>();
    }

    public class LessonQuizAnswerInput
    {
        public string QuestionId { get; set; }
        public List<string> SelectedOptionIds { get; set; } = new List<string>();
    }

    public class LessonQuizSubmitRequest
    {
        public int LessonId { get; set; }
        public List<LessonQuizAnswerInput> Answers { get; set; } = new List<LessonQuizAnswerInput>();
    }

    public class LessonQuizQuestionFeedback
    {
        public string QuestionId { get; set; }
        public int Index { get; set; }
        public bool IsCorrect { get; set; }
        public List<string> SelectedOptionIds { get; set; } = new List<string>();
        public List<string> CorrectOptionIds { get; set; } = new List<string>();
        public string Explanation { get; set; }
    }

    public class LessonQuizGradeResult
    {
        public int AttemptId { get; set; }
        public int AttemptNumber { get; set; }
        public int CorrectCount { get; set; }
        public int TotalQuestions { get; set; }
        public decimal Score { get; set; }
        public decimal PassScore { get; set; }
        public bool IsPassed { get; set; }
        public bool NeedsReview => !IsPassed;
        public string RecommendationMessage { get; set; }
        public List<LessonQuizQuestionFeedback> Details { get; set; } = new List<LessonQuizQuestionFeedback>();
    }

    public class WeakContentEvaluation
    {
        public bool NeedsReview { get; set; }
        public string ReviewReason { get; set; }
        public string RecommendedStep { get; set; } // "theory" | "practice" | "quiz"
        public string NextStepLabel { get; set; }
    }

    /// <summary>
    /// Logic thuần cho Lộ trình học trong Lesson:
    /// - Kiểm tra &amp; chuẩn hóa câu hỏi kiểm tra nội tuyến ({Q1} 1 lựa chọn, {Q2} nhiều lựa chọn)
    /// - Chấm điểm bài kiểm tra cuối bài
    /// - Đánh giá nội dung còn yếu để gợi ý học sinh ôn tập lại
    /// </summary>
    public static class LessonLearningPath
    {
        public const int MaxQuizQuestions = 50;
        public const int MinOptionsPerQuestion = 2;
        public const int MaxOptionsPerQuestion = 6;
        public const decimal DefaultPassScore = 6.5m;

        public static List<LessonQuizQuestion> ParseQuizJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<LessonQuizQuestion>();
            try
            {
                return JsonConvert.DeserializeObject<List<LessonQuizQuestion>>(json)
                    ?? new List<LessonQuizQuestion>();
            }
            catch
            {
                return new List<LessonQuizQuestion>();
            }
        }

        public static bool ValidateAndNormalizeQuiz(
            string rawJson,
            out string normalizedJson,
            out List<LessonQuizQuestion> normalizedQuestions,
            out string error)
        {
            normalizedJson = null;
            normalizedQuestions = new List<LessonQuizQuestion>();
            error = null;

            if (string.IsNullOrWhiteSpace(rawJson))
            {
                return true;
            }

            List<LessonQuizQuestion> parsed;
            try
            {
                parsed = JsonConvert.DeserializeObject<List<LessonQuizQuestion>>(rawJson);
            }
            catch
            {
                error = "Dữ liệu JSON câu hỏi kiểm tra của bài học không hợp lệ.";
                return false;
            }

            if (parsed == null || parsed.Count == 0)
            {
                return true;
            }

            if (!ValidateAndNormalizeQuiz(parsed, out normalizedQuestions, out error))
            {
                return false;
            }

            normalizedJson = normalizedQuestions.Count > 0
                ? JsonConvert.SerializeObject(normalizedQuestions)
                : null;
            return true;
        }

        public static bool ValidateAndNormalizeQuiz(
            IReadOnlyList<LessonQuizQuestion> questions,
            out List<LessonQuizQuestion> normalized,
            out string error)
        {
            normalized = new List<LessonQuizQuestion>();
            error = null;

            if (questions == null || questions.Count == 0)
            {
                return true;
            }

            if (questions.Count > MaxQuizQuestions)
            {
                error = $"Bài kiểm tra trong mỗi bài học tối đa {MaxQuizQuestions} câu hỏi.";
                return false;
            }

            for (int i = 0; i < questions.Count; i++)
            {
                int qNum = i + 1;
                var q = questions[i];
                if (q == null)
                {
                    error = $"Câu hỏi số {qNum} bị trống.";
                    return false;
                }

                if (q.QuestionType != QuestionType.SingleChoice && q.QuestionType != QuestionType.MultipleChoice)
                {
                    error = $"Câu hỏi số {qNum}: bài kiểm tra trong bài học chỉ hỗ trợ loại 1 lựa chọn ({{Q1}}) hoặc nhiều lựa chọn ({{Q2}}).";
                    return false;
                }

                string content = (q.Content ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(content))
                {
                    error = $"Câu hỏi số {qNum} chưa nhập nội dung câu hỏi.";
                    return false;
                }

                var rawOptions = q.Options ?? new List<LessonQuizOption>();
                var cleanOptions = new List<LessonQuizOption>();
                var oldToNewId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int j = 0; j < rawOptions.Count; j++)
                {
                    var opt = rawOptions[j];
                    string optText = (opt?.Text ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(optText)) continue;

                    string newId = ((char)('A' + cleanOptions.Count)).ToString();
                    string oldId = !string.IsNullOrWhiteSpace(opt?.Id) ? opt.Id.Trim() : newId;
                    oldToNewId[oldId] = newId;
                    cleanOptions.Add(new LessonQuizOption { Id = newId, Text = optText });
                }

                if (cleanOptions.Count < MinOptionsPerQuestion || cleanOptions.Count > MaxOptionsPerQuestion)
                {
                    error = $"Câu hỏi số {qNum} cần từ {MinOptionsPerQuestion} đến {MaxOptionsPerQuestion} phương án trả lời.";
                    return false;
                }

                var validOptionIds = new HashSet<string>(cleanOptions.Select(o => o.Id), StringComparer.OrdinalIgnoreCase);
                var normalizedCorrect = new List<string>();
                foreach (var cid in (q.CorrectOptionIds ?? new List<string>()))
                {
                    if (string.IsNullOrWhiteSpace(cid)) continue;
                    string key = cid.Trim();
                    if (!oldToNewId.TryGetValue(key, out var mapped)) continue;
                    if (validOptionIds.Contains(mapped) && !normalizedCorrect.Contains(mapped, StringComparer.OrdinalIgnoreCase))
                    {
                        normalizedCorrect.Add(mapped);
                    }
                }

                if (q.QuestionType == QuestionType.SingleChoice && normalizedCorrect.Count != 1)
                {
                    error = $"Câu hỏi số {qNum} ({{Q1}} - 1 lựa chọn) phải có đúng 1 đáp án đúng.";
                    return false;
                }

                if (q.QuestionType == QuestionType.MultipleChoice && normalizedCorrect.Count < 2)
                {
                    error = $"Câu hỏi số {qNum} ({{Q2}} - nhiều lựa chọn) phải có ít nhất 2 đáp án đúng.";
                    return false;
                }

                normalized.Add(new LessonQuizQuestion
                {
                    Id = "q" + qNum,
                    QuestionType = q.QuestionType,
                    Content = content,
                    Options = cleanOptions,
                    CorrectOptionIds = normalizedCorrect.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    Explanation = string.IsNullOrWhiteSpace(q.Explanation) ? null : q.Explanation.Trim()
                });
            }

            return true;
        }

        public static List<LessonQuizStudentQuestionViewModel> ToStudentQuestions(IReadOnlyList<LessonQuizQuestion> questions)
        {
            if (questions == null || questions.Count == 0) return new List<LessonQuizStudentQuestionViewModel>();
            return questions.Select((q, idx) => new LessonQuizStudentQuestionViewModel
            {
                Id = q.Id,
                Index = idx + 1,
                QuestionType = q.QuestionType,
                Content = q.Content,
                Options = (q.Options ?? new List<LessonQuizOption>())
                    .Select(o => new LessonQuizOption { Id = o.Id, Text = o.Text })
                    .ToList()
            }).ToList();
        }

        public static LessonQuizGradeResult GradeQuiz(
            IReadOnlyList<LessonQuizQuestion> questions,
            IReadOnlyList<LessonQuizAnswerInput> submittedAnswers,
            decimal passScore = DefaultPassScore)
        {
            decimal effectivePass = passScore > 0m && passScore <= 10m ? passScore : DefaultPassScore;
            var result = new LessonQuizGradeResult
            {
                TotalQuestions = questions?.Count ?? 0,
                PassScore = effectivePass
            };

            if (questions == null || questions.Count == 0)
            {
                result.Score = 0m;
                result.IsPassed = false;
                return result;
            }

            var submittedMap = (submittedAnswers ?? new List<LessonQuizAnswerInput>())
                .Where(a => a != null && !string.IsNullOrWhiteSpace(a.QuestionId))
                .GroupBy(a => a.QuestionId.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.Last().SelectedOptionIds ?? new List<string>(),
                    StringComparer.OrdinalIgnoreCase);

            int correctCount = 0;

            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                submittedMap.TryGetValue(q.Id ?? string.Empty, out var selectedRaw);
                var selectedSet = new HashSet<string>(
                    (selectedRaw ?? new List<string>())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(s => s.Trim().ToUpperInvariant()),
                    StringComparer.OrdinalIgnoreCase);

                var correctSet = new HashSet<string>(
                    (q.CorrectOptionIds ?? new List<string>())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(s => s.Trim().ToUpperInvariant()),
                    StringComparer.OrdinalIgnoreCase);

                bool isCorrect = selectedSet.Count == correctSet.Count && selectedSet.SetEquals(correctSet);
                if (isCorrect) correctCount++;

                result.Details.Add(new LessonQuizQuestionFeedback
                {
                    QuestionId = q.Id,
                    Index = i + 1,
                    IsCorrect = isCorrect,
                    SelectedOptionIds = selectedSet.OrderBy(x => x).ToList(),
                    CorrectOptionIds = correctSet.OrderBy(x => x).ToList(),
                    Explanation = q.Explanation
                });
            }

            result.CorrectCount = correctCount;
            result.Score = Math.Round((decimal)correctCount * 10m / questions.Count, 2);
            result.IsPassed = result.Score >= effectivePass;
            result.RecommendationMessage = result.IsPassed
                ? $"Xuất sắc! Bạn đạt {result.Score:0.##}/10 ({correctCount}/{questions.Count} câu đúng) và đã vượt qua bài kiểm tra."
                : $"Bạn đạt {result.Score:0.##}/10 ({correctCount}/{questions.Count} câu đúng, dưới ngưỡng {effectivePass:0.##}/10). Hãy xem lại phần Lý thuyết của bài học này rồi làm lại kiểm tra nhé!";

            return result;
        }

        public static WeakContentEvaluation EvaluateLessonProgress(
            LearningStatus theoryStatus,
            bool hasPractice,
            PracticeStatus? practiceStatus,
            decimal? practiceScore,
            bool hasQuiz,
            int quizAttemptsCount,
            decimal? bestQuizScore,
            decimal quizPassScore)
        {
            decimal passThreshold = quizPassScore > 0m && quizPassScore <= 10m ? quizPassScore : DefaultPassScore;
            var eval = new WeakContentEvaluation();

            bool weakQuiz = hasQuiz && quizAttemptsCount > 0 && (!bestQuizScore.HasValue || bestQuizScore.Value < passThreshold);
            bool weakPractice = hasPractice && practiceScore.HasValue && practiceScore.Value < DefaultPassScore;

            if (weakQuiz && weakPractice)
            {
                eval.NeedsReview = true;
                eval.RecommendedStep = "theory";
                eval.ReviewReason = $"Kiểm tra đạt {bestQuizScore:0.##}/10 (dưới {passThreshold:0.##}) và Thực hành đạt {practiceScore:0.##}/10 — nên ôn lại Lý thuyết, Thực hành và làm lại Kiểm tra.";
                eval.NextStepLabel = "Ôn lại lý thuyết";
                return eval;
            }

            if (weakQuiz)
            {
                eval.NeedsReview = true;
                eval.RecommendedStep = "theory";
                eval.ReviewReason = $"Điểm kiểm tra cuối bài đạt {bestQuizScore:0.##}/10 (dưới ngưỡng {passThreshold:0.##}/10) — nên xem lại Lý thuyết và làm lại bài kiểm tra.";
                eval.NextStepLabel = "Xem lại lý thuyết & thi lại";
                return eval;
            }

            if (weakPractice)
            {
                eval.NeedsReview = true;
                eval.RecommendedStep = "practice";
                eval.ReviewReason = $"Điểm bài thực hành đạt {practiceScore:0.##}/10 (dưới {DefaultPassScore:0.##}/10) — nên xem lại Lý thuyết và củng cố phần Thực hành.";
                eval.NextStepLabel = "Ôn lại thực hành";
                return eval;
            }

            // Gợi ý bước tiếp theo theo đúng thứ tự Lý thuyết → Thực hành → Kiểm tra
            if (theoryStatus != LearningStatus.Completed)
            {
                eval.RecommendedStep = "theory";
                eval.NextStepLabel = theoryStatus == LearningStatus.Learning ? "Học tiếp lý thuyết" : "Bắt đầu học lý thuyết";
            }
            else if (hasPractice && practiceStatus != PracticeStatus.Submitted && practiceStatus != PracticeStatus.Graded)
            {
                eval.RecommendedStep = "practice";
                eval.NextStepLabel = practiceStatus == PracticeStatus.InProgress ? "Tiếp tục thực hành" : "Làm bài thực hành";
            }
            else if (hasQuiz && quizAttemptsCount == 0)
            {
                eval.RecommendedStep = "quiz";
                eval.NextStepLabel = "Làm bài kiểm tra cuối bài";
            }
            else
            {
                eval.RecommendedStep = "theory";
                eval.NextStepLabel = "Ôn tập lại bài học";
            }

            return eval;
        }

        /// <summary>
        /// Loại bỏ thẻ script/iframe/event handler và URL javascript: trước khi hiển thị hướng dẫn thực hành trên trang bài học.
        /// </summary>
        public static string SanitizePracticeHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            string cleaned = System.Text.RegularExpressions.Regex.Replace(
                html,
                @"<\s*(script|style|iframe|object|embed|svg|form|meta|base|link)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"<\s*(script|style|iframe|object|embed|svg|form|meta|base|link)\b[^>]*/?\s*>",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"\s+on[a-z0-9_-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            cleaned = System.Text.RegularExpressions.Regex.Replace(
                cleaned,
                @"(href|src|xlink:href|formaction)\s*=\s*([""']?)\s*(?:javascript\s*:|vbscript\s*:|data\s*:(?!image/(?:png|jpe?g|gif|webp);base64,))[^""'\s>]*",
                "$1=$2#",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return cleaned;
        }
    }
}
