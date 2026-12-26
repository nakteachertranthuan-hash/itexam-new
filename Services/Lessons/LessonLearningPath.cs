using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Security;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using itexam_v2.Services.Questions;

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
        public string QuizVersionToken { get; set; }
        public List<LessonQuizAnswerInput> Answers { get; set; } = new List<LessonQuizAnswerInput>();
    }

    // Opaque authenticated token: an exposed raw key hash could be brute-forced
    // using the small answer space. Bind it to the exact quiz and pupil, not time.
    internal static class LessonQuizVersion
    {
        private const string Purpose = "ITExam.LessonQuizVersion.v1";
        internal static bool HasTokenShape(string token)
        {
            return !string.IsNullOrEmpty(token) && token.Length <= 256 && token[token.Length-1] >= '0' && token[token.Length-1] <= '2' &&
                token.All(c => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' ||
                    c >= '0' && c <= '9' || c == '-' || c == '_');
        }

        private static byte[] Digest(int pupilId, int schoolId, int lessonId, string exactJson, decimal passScore)
        {
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes, Encoding.UTF8))
            using (var sha = SHA256.Create())
            {
                writer.Write(pupilId);
                writer.Write(schoolId);
                writer.Write(lessonId);
                writer.Write(exactJson ?? "");
                writer.Write(passScore.ToString("G29", CultureInfo.InvariantCulture));
                writer.Flush();
                return sha.ComputeHash(bytes.ToArray());
            }
        }

        internal static string Issue(int pupilId, int schoolId, int lessonId, string exactJson, decimal passScore)
        {
            return HttpServerUtility.UrlTokenEncode(MachineKey.Protect(
                Digest(pupilId, schoolId, lessonId, exactJson, passScore), Purpose));
        }

        internal static bool Matches(string token, int pupilId, int schoolId, int lessonId,
            string exactJson, decimal passScore)
        {
            if (!HasTokenShape(token)) return false;
            try
            {
                var decoded = HttpServerUtility.UrlTokenDecode(token);
                if (decoded == null || decoded.Length == 0) return false;
                var digest = MachineKey.Unprotect(decoded, Purpose);
                var expected = Digest(pupilId, schoolId, lessonId, exactJson, passScore);
                if (digest == null || digest.Length != expected.Length) return false;
                int difference = 0;
                for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ digest[i];
                return difference == 0;
            }
            catch (CryptographicException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NullReferenceException) { return false; } // malformed MachineKey payload on Mono
            catch (IndexOutOfRangeException) { return false; }
        }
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

        internal const int MaxQuizJsonLength = 512 * 1024;
        internal const int MaxStoredQuizJsonLength = 1024 * 1024;
        internal const int MaxQuizTextLength = 8192;
        private static readonly HashSet<string> QuestionFields = new HashSet<string>(
            new[] { "Id", "QuestionType", "Content", "Options", "CorrectOptionIds", "Explanation" },
            StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> OptionFields = new HashSet<string>(
            new[] { "Id", "Text" }, StringComparer.OrdinalIgnoreCase);

        public static List<LessonQuizQuestion> ParseQuizJson(string json) =>
            TryParseStoredQuiz(json, out var questions) ? questions : new List<LessonQuizQuestion>();

        // Read-only compatibility. Never rewrite historical quiz bytes/IDs or recompute old
        // grades. Old Json.NET syntax/casing and numeric/enum names for Q1/Q2 are readable if
        // shape and reference meaning are unambiguous; malformed history is unavailable.
        public static bool TryParseStoredQuiz(string json, out List<LessonQuizQuestion> questions)
        {
            questions = new List<LessonQuizQuestion>();
            if (json != null && json.Length > MaxStoredQuizJsonLength) return false;
            if (string.IsNullOrWhiteSpace(json) || string.Equals(json.Trim(), "null", StringComparison.Ordinal))
                return true;
            if (!TryReadQuiz(json, strict: false, out var parsed))
                return false;
            var questionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var q in parsed)
            {
                if (!QuestionJson.SafeId(q.Id) || q.Id != q.Id.Trim() || !questionIds.Add(q.Id) ||
                    !ValidateQuestionFields(q, allowBlankOptions: false, out _)) return false;
            }
            questions = parsed;
            return true;
        }

        private static JToken Field(JObject value, string name) => value.GetValue(name, StringComparison.OrdinalIgnoreCase);

        private static bool StringField(JToken token, out string value, bool optional = false)
        {
            value = null;
            if (token == null || token.Type == JTokenType.Null) return optional;
            if (token.Type != JTokenType.String) return false;
            value = (string)token;
            return value.Length <= MaxQuizTextLength;
        }

        private static bool TryQuestionType(JToken token, bool strict, out QuestionType type)
        {
            type = QuestionType.SingleChoice;
            if (token == null) return !strict; // previous DTO default for historical reads
            if (token.Type != JTokenType.Integer && (strict || token.Type != JTokenType.String)) return false;
            string value = token.Type == JTokenType.String ? (string)token : token.ToString(Formatting.None);
            if (value == "1" || (!strict && string.Equals(value, "SingleChoice", StringComparison.OrdinalIgnoreCase)))
                return true;
            if (value == "2" || (!strict && string.Equals(value, "MultipleChoice", StringComparison.OrdinalIgnoreCase)))
            {
                type = QuestionType.MultipleChoice;
                return true;
            }
            return false;
        }

        private static bool TryReadQuiz(string raw, bool strict, out List<LessonQuizQuestion> questions)
        {
            questions = new List<LessonQuizQuestion>();
            if (!QuestionJson.TryReadArray(raw, strict ? MaxQuizJsonLength : MaxStoredQuizJsonLength, strict, out var array) ||
                array.Count > MaxQuizQuestions) return false;
            foreach (var token in array)
            {
                if (!(token is JObject item) ||
                    (strict && item.Properties().Any(p => !QuestionFields.Contains(p.Name))) ||
                    !StringField(Field(item, "Id"), out var id, optional: true) ||
                    !TryQuestionType(Field(item, "QuestionType"), strict, out var type) ||
                    !StringField(Field(item, "Content"), out var content) ||
                    !StringField(Field(item, "Explanation"), out var explanation, optional: true) ||
                    !(Field(item, "Options") is JArray options) || options.Count > MaxOptionsPerQuestion ||
                    !(Field(item, "CorrectOptionIds") is JArray key) || key.Count > MaxOptionsPerQuestion)
                    return false;
                var q = new LessonQuizQuestion { Id = id, QuestionType = type, Content = content, Explanation = explanation };
                foreach (var option in options)
                {
                    if (!(option is JObject obj) ||
                        (strict && obj.Properties().Any(p => !OptionFields.Contains(p.Name))) ||
                        !StringField(Field(obj, "Id"), out var optionId) ||
                        !StringField(Field(obj, "Text"), out var optionText))
                        return false;
                    q.Options.Add(new LessonQuizOption { Id = optionId, Text = optionText });
                }
                foreach (var correct in key)
                {
                    if (!StringField(correct, out var correctId)) return false;
                    q.CorrectOptionIds.Add(correctId);
                }
                questions.Add(q);
            }
            return true;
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
            // The UI posts an empty string to deliberately remove a valid quiz, not a JSON null.
            if (rawJson == null) return true;
            if (rawJson.Length > MaxQuizJsonLength)
            {
                error = "Dữ liệu câu hỏi kiểm tra vượt quá 512 Ki ký tự. Hãy rút gọn nội dung.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(rawJson)) return true;
            if (!TryReadQuiz(rawJson, strict: true, out var parsed))
            {
                error = "JSON câu hỏi kiểm tra không hợp lệ hoặc vượt giới hạn. Mỗi bài tối đa 50 câu, mỗi câu tối đa 6 phương án; hãy kiểm tra kiểu dữ liệu và trường trùng.";
                return false;
            }
            if (!ValidateAndNormalizeQuiz(parsed, out normalizedQuestions, out error)) return false;
            normalizedJson = normalizedQuestions.Count > 0 ? JsonConvert.SerializeObject(normalizedQuestions) : null;
            if (normalizedJson != null && normalizedJson.Length > MaxQuizJsonLength)
            {
                normalizedJson = null;
                normalizedQuestions.Clear();
                error = "Dữ liệu câu hỏi kiểm tra vượt quá 512 Ki ký tự. Hãy rút gọn nội dung.";
                return false;
            }
            return true;
        }

        private static bool ValidateQuestionFields(LessonQuizQuestion q, bool allowBlankOptions, out string error)
        {
            error = null;
            if (q == null || (q.QuestionType != QuestionType.SingleChoice && q.QuestionType != QuestionType.MultipleChoice))
                error = "chỉ hỗ trợ loại 1 lựa chọn ({Q1}) hoặc nhiều lựa chọn ({Q2}).";
            else if (string.IsNullOrWhiteSpace(q.Content) || q.Content.Length > MaxQuizTextLength ||
                (q.Explanation != null && q.Explanation.Length > MaxQuizTextLength))
                error = "nội dung câu hỏi không được trống; nội dung và giải thích tối đa 8192 ký tự mỗi trường.";
            else if (q.Options == null || q.Options.Count < MinOptionsPerQuestion || q.Options.Count > MaxOptionsPerQuestion ||
                q.CorrectOptionIds == null || q.CorrectOptionIds.Count > MaxOptionsPerQuestion)
                error = "cần từ 2 đến 6 phương án và tối đa 6 đáp án được chọn.";
            if (error != null) return false;

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nonblankIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var option in q.Options)
            {
                if (option == null || !QuestionJson.SafeId(option.Id) || !ids.Add(option.Id.Trim()) ||
                    option.Text == null || option.Text.Length > MaxQuizTextLength)
                {
                    error = "phương án có mã trùng hoặc không hợp lệ; nội dung tối đa 8192 ký tự.";
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(option.Text))
                    nonblankIds.Add(option.Id.Trim());
                else if (!allowBlankOptions)
                {
                    error = "phương án lịch sử trống.";
                    return false;
                }
            }
            if (nonblankIds.Count < MinOptionsPerQuestion)
            {
                error = "cần ít nhất 2 phương án có nội dung.";
                return false;
            }

            var correctIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var correct in q.CorrectOptionIds)
            {
                if (!QuestionJson.SafeId(correct) || !nonblankIds.Contains(correct.Trim()) ||
                    !correctIds.Add(correct.Trim()))
                {
                    error = "đáp án đúng bị trùng, không tồn tại hoặc là phương án trống.";
                    return false;
                }
            }

            if (q.QuestionType == QuestionType.SingleChoice && correctIds.Count != 1)
                error = "{Q1} phải có đúng 1 đáp án đúng.";
            if (q.QuestionType == QuestionType.MultipleChoice && correctIds.Count < 2)
                error = "{Q2} phải có ít nhất 2 đáp án đúng.";
            return error == null;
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

            var questionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < questions.Count; i++)
            {
                int qNum = i + 1;
                var q = questions[i];
                if (q == null || (q.Id != null && (!QuestionJson.SafeId(q.Id) || !questionIds.Add(q.Id.Trim()))))
                {
                    error = $"Câu hỏi số {qNum}: mã câu hỏi trùng hoặc không hợp lệ.";
                    return false;
                }
                if (!ValidateQuestionFields(q, allowBlankOptions: true, out var fieldError))
                {
                    error = $"Câu hỏi số {qNum}: {fieldError}";
                    return false;
                }
                string content = q.Content.Trim();
                var cleanOptions = new List<LessonQuizOption>();
                var oldToNewId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var option in q.Options)
                {
                    if (string.IsNullOrWhiteSpace(option.Text)) continue;
                    string newId = ((char)('A' + cleanOptions.Count)).ToString();
                    oldToNewId.Add(option.Id.Trim(), newId);
                    cleanOptions.Add(new LessonQuizOption { Id = newId, Text = option.Text.Trim() });
                }
                var normalizedCorrect = q.CorrectOptionIds.Select(cid => oldToNewId[cid.Trim()]).ToList();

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

        internal static bool ValidSubmittedQuizAnswers(IReadOnlyList<LessonQuizQuestion> questions,
            IReadOnlyList<LessonQuizAnswerInput> submitted)
        {
            if (submitted == null) return true; // wholly unanswered remains valid
            if (submitted.Count > MaxQuizQuestions) return false;
            var map = questions.ToDictionary(q => q.Id, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var answer in submitted)
            {
                if (answer == null || !QuestionJson.SafeId(answer.QuestionId) ||
                    !seen.Add(answer.QuestionId.Trim()) || !map.TryGetValue(answer.QuestionId.Trim(), out var question))
                    return false;
                var ids = answer.SelectedOptionIds;
                if (ids == null) continue; // form binder may omit unchecked choices
                if (ids.Count > MaxOptionsPerQuestion || (question.QuestionType == QuestionType.SingleChoice && ids.Count > 1))
                    return false;
                var optionIds = new HashSet<string>(question.Options.Select(o => o.Id.Trim()), StringComparer.OrdinalIgnoreCase);
                var seenOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in ids)
                    if (!QuestionJson.SafeId(id) || !seenOptions.Add(id.Trim()) || !optionIds.Contains(id.Trim()))
                        return false;
            }
            return true;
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

        /// <summary>Ordinary rich-text instructions share the same parsed allowlist as exam and lesson content.</summary>
        public static string SanitizePracticeHtml(string html) =>
            itexam_v2.Helpers.Security.RichTextHtml.Sanitize(html);
    }
}
