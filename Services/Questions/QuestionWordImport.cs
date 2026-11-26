using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.QuestionPayloads;
using Newtonsoft.Json;

namespace itexam_v2.Services.Questions
{
    public class WordRunSegment
    {
        public string Text { get; set; }
        public bool IsBold { get; set; }
        public bool IsYellowHighlight { get; set; }
    }

    public class WordParagraphLine
    {
        public int LineNumber { get; set; }
        public string RawText { get; set; }
        public string TrimmedText { get; set; }
        public bool HasUnsupportedMedia { get; set; }
        public List<WordRunSegment> Segments { get; set; } = new List<WordRunSegment>();
    }

    public class QuestionWordImportItem
    {
        public int QuestionIndex { get; set; }
        public int LineNumber { get; set; }
        public string Tag { get; set; }
        public QuestionType? QuestionType { get; set; }
        public QuestionDifficulty Difficulty { get; set; }
        public QuestionScoringRule ScoringRule { get; set; }
        public string ContentText { get; set; }
        public string ContentHtml { get; set; }
        public string OptionsJson { get; set; }
        public string AnswerKeyJson { get; set; }
        public string ExplanationHtml { get; set; }
        public string AnswerSummary { get; set; }
        public List<string> Errors { get; } = new List<string>();
        public bool IsValid => Errors.Count == 0;
    }

    public class QuestionWordImportRowResult
    {
        public int QuestionIndex { get; set; }
        public int LineNumber { get; set; }
        public string Tag { get; set; }
        public string QuestionTypeName { get; set; }
        public string DifficultyName { get; set; }
        public string ContentPreview { get; set; }
        public string AnswerSummary { get; set; }
        /// <summary>"valid" | "error" | "created"</summary>
        public string Status { get; set; }
        public string Message { get; set; }
        public int? CreatedQuestionId { get; set; }
    }

    public class QuestionWordImportResultViewModel
    {
        public int TotalQuestions { get; set; }
        public int ValidQuestions { get; set; }
        public int ErrorQuestions { get; set; }
        public int CreatedQuestions { get; set; }
        public List<QuestionWordImportRowResult> Rows { get; set; } = new List<QuestionWordImportRowResult>();
    }

    /// <summary>
    /// Đọc, phân tích, kiểm tra và tạo tệp mẫu Word (.docx) cho tính năng nhập câu hỏi hàng loạt; không truy cập cơ sở dữ liệu.
    /// </summary>
    public static class QuestionWordImport
    {
        public const int MaxQuestions = 200;
        public const int MaxFileBytes = 5 * 1024 * 1024;
        public const long MaxUncompressedBytes = 25L * 1024 * 1024;

        private static readonly Regex QuestionTagPattern = new Regex(
            @"^\{Q([A-Za-z0-9]+)(?::([A-Za-zÀ-ỹ]+))?\}\s*(.*)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

        private static readonly Regex ExplanationPattern = new Regex(
            @"^(?:\{G\}|Giải\s+thích\s*:)\s*(.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

        private static readonly Regex ChoicePrefixPattern = new Regex(
            @"^\s*([A-Fa-f]|[1-6])[.)]\s+",
            RegexOptions.Compiled);

        private static readonly Regex TrueFalseLeadingPattern = new Regex(
            @"^(?:(?:[A-Za-z]|\d{1,2})[.)]\s*)?\[(Đ|đ|S|s)\]\s*(.*)$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex TrueFalseTrailingPattern = new Regex(
            @"^(?:(?:[A-Za-z]|\d{1,2})[.)]\s+)?(.*?)\s*\[(Đ|đ|S|s)\]$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex BlankPlaceholderPattern = new Regex(
            @"\{\{(\d+)\}\}",
            RegexOptions.Compiled);

        private static readonly Regex BlankAnswerPattern = new Regex(
            @"^(\d+)\s*=\s*(.*)$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex DistractorPattern = new Regex(
            @"^(?:Nhiễu|Nhieu)\s*=\s*(.*)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

        private static readonly Regex OrderingPrefixPattern = new Regex(
            @"^(?:(?:Bước\s+)?\d+\s*[:.)]\s+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static model_Result<List<QuestionWordImportItem>> Parse(
            Stream stream,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule,
            IQuestionStrategyFactory strategyFactory = null)
        {
            const string unreadable = "Không đọc được tệp Word. Vui lòng dùng tệp .docx hợp lệ (Word 2007 trở lên).";
            if (stream == null)
                return model_Result<List<QuestionWordImportItem>>.Fail("Vui lòng chọn tệp Word (.docx).");

            if (!stream.CanSeek)
            {
                var copy = new MemoryStream();
                stream.CopyTo(copy);
                stream = copy;
            }
            stream.Position = 0;

            try
            {
                if (UncompressedSize(stream) > MaxUncompressedBytes)
                    return model_Result<List<QuestionWordImportItem>>.Fail("Tệp có dữ liệu quá lớn. Mỗi tệp tối đa " + MaxQuestions + " câu hỏi.");
            }
            catch (Exception)
            {
                return model_Result<List<QuestionWordImportItem>>.Fail(unreadable);
            }

            List<WordParagraphLine> lines;
            try
            {
                stream.Position = 0;
                lines = ReadParagraphLines(stream);
            }
            catch (Exception)
            {
                return model_Result<List<QuestionWordImportItem>>.Fail(unreadable);
            }

            if (lines.Count == 0)
                return model_Result<List<QuestionWordImportItem>>.Fail("Tệp Word không có nội dung câu hỏi nào.");

            return ParseLines(lines, defaultDifficulty, defaultScoringRule, strategyFactory ?? new QuestionStrategyFactory());
        }

        internal static model_Result<List<QuestionWordImportItem>> ParseLines(
            IReadOnlyList<WordParagraphLine> lines,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule,
            IQuestionStrategyFactory strategyFactory)
        {
            var items = new List<QuestionWordImportItem>();
            var blocks = new List<QuestionBlock>();
            QuestionBlock current = null;
            int questionIndex = 0;

            foreach (var line in lines)
            {
                var tagMatch = QuestionTagPattern.Match(line.TrimmedText);
                if (tagMatch.Success)
                {
                    if (current != null) blocks.Add(current);
                    questionIndex++;
                    if (questionIndex > MaxQuestions || items.Count + questionIndex > MaxQuestions)
                        return model_Result<List<QuestionWordImportItem>>.Fail("Mỗi tệp chỉ được nhập tối đa " + MaxQuestions + " mục/câu hỏi.");

                    current = new QuestionBlock
                    {
                        QuestionIndex = questionIndex,
                        HeaderLine = line,
                        TagCode = tagMatch.Groups[1].Value.Trim().ToUpperInvariant(),
                        DifficultyCode = tagMatch.Groups[2].Success ? tagMatch.Groups[2].Value.Trim().ToUpperInvariant() : null,
                        StemText = tagMatch.Groups[3].Value.Trim()
                    };
                    continue;
                }

                if (current == null)
                {
                    if (items.Count >= MaxQuestions)
                        return model_Result<List<QuestionWordImportItem>>.Fail(
                            "Tệp Word có quá nhiều dòng nội dung trước thẻ câu hỏi đầu tiên (tối đa " + MaxQuestions + " mục xem trước). Vui lòng đặt thẻ {Q1}–{Q5} hoặc {Q8} ngay đầu mỗi câu hỏi.");

                    items.Add(new QuestionWordImportItem
                    {
                        QuestionIndex = 0,
                        LineNumber = line.LineNumber,
                        Tag = "(chưa có thẻ)",
                        Difficulty = defaultDifficulty,
                        ScoringRule = defaultScoringRule,
                        ContentText = line.TrimmedText,
                        ContentHtml = ToSafeHtml(line.TrimmedText)
                    });
                    items[items.Count - 1].Errors.Add(
                        "Dòng " + line.LineNumber + ": nội dung nằm trước thẻ câu hỏi đầu tiên ({Q1}, {Q2}, {Q3}, {Q4}, {Q5}, {Q8}).");
                    continue;
                }

                current.BodyLines.Add(line);
            }

            if (current != null) blocks.Add(current);

            if (blocks.Count == 0 && items.Count == 0)
                return model_Result<List<QuestionWordImportItem>>.Fail("Không tìm thấy câu hỏi nào có thẻ {Q1}, {Q2}, {Q3}, {Q4}, {Q5} hoặc {Q8}.");

            foreach (var block in blocks)
            {
                items.Add(BuildQuestionItem(block, defaultDifficulty, defaultScoringRule, strategyFactory));
            }

            return model_Result<List<QuestionWordImportItem>>.Success(items);
        }

        private static QuestionWordImportItem BuildQuestionItem(
            QuestionBlock block,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule,
            IQuestionStrategyFactory strategyFactory)
        {
            string fullTag = "{Q" + block.TagCode + "}";
            var item = new QuestionWordImportItem
            {
                QuestionIndex = block.QuestionIndex,
                LineNumber = block.HeaderLine.LineNumber,
                Tag = fullTag,
                Difficulty = defaultDifficulty,
                ScoringRule = defaultScoringRule,
                ContentText = block.StemText,
                ContentHtml = ToSafeHtml(block.StemText)
            };

            if (!string.IsNullOrEmpty(block.DifficultyCode))
            {
                if (TryParseDifficulty(block.DifficultyCode, out var parsedDiff))
                {
                    item.Difficulty = parsedDiff;
                }
                else
                {
                    item.Errors.Add("Dòng " + block.HeaderLine.LineNumber + ": mã mức độ '" + block.DifficultyCode + "' không hợp lệ (dùng NB, TH, VD hoặc VDC).");
                }
            }

            if (block.HeaderLine.HasUnsupportedMedia)
            {
                item.Errors.Add("Dòng " + block.HeaderLine.LineNumber + ": câu hỏi có hình ảnh/đối tượng nhúng chưa hỗ trợ nhập từ Word. Vui lòng tạo hoặc chỉnh sửa câu này trên biểu mẫu web.");
            }

            var bodyLines = new List<WordParagraphLine>();
            var explanationLines = new List<string>();
            foreach (var line in block.BodyLines)
            {
                if (line.HasUnsupportedMedia)
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": có hình ảnh/đối tượng nhúng chưa hỗ trợ nhập từ Word. Vui lòng tạo hoặc chỉnh sửa câu này trên biểu mẫu web.");
                    if (string.IsNullOrWhiteSpace(line.TrimmedText))
                        continue;
                }

                var expMatch = ExplanationPattern.Match(line.TrimmedText);
                if (expMatch.Success)
                {
                    explanationLines.Add(expMatch.Groups[1].Value.Trim());
                }
                else
                {
                    bodyLines.Add(line);
                }
            }

            if (explanationLines.Count > 0)
            {
                item.ExplanationHtml = ToSafeHtml(string.Join("\n", explanationLines));
            }

            switch (block.TagCode)
            {
                case "1":
                    item.QuestionType = QuestionType.SingleChoice;
                    ParseChoice(item, bodyLines, isMultiple: false);
                    break;
                case "2":
                    item.QuestionType = QuestionType.MultipleChoice;
                    ParseChoice(item, bodyLines, isMultiple: true);
                    break;
                case "3":
                    item.QuestionType = QuestionType.TrueFalseCluster;
                    ParseTrueFalse(item, bodyLines);
                    break;
                case "4":
                    item.QuestionType = QuestionType.FillInBlankDragDrop;
                    ParseFillInBlank(item, bodyLines);
                    break;
                case "5":
                    item.QuestionType = QuestionType.Matching;
                    ParseMatching(item, bodyLines);
                    break;
                case "6":
                    item.Errors.Add("Dòng " + block.HeaderLine.LineNumber + ": thẻ {Q6} (Tự luận) hiện chưa được hỗ trợ nhập từ Word.");
                    break;
                case "7":
                    item.Errors.Add("Dòng " + block.HeaderLine.LineNumber + ": thẻ {Q7} (Thực hành) chưa hỗ trợ nhập từ Word ở đợt này.");
                    break;
                case "8":
                    item.QuestionType = QuestionType.Ordering;
                    if (item.ScoringRule == QuestionScoringRule.PartialProgressive)
                        item.ScoringRule = QuestionScoringRule.PartialEqual;
                    ParseOrdering(item, bodyLines);
                    break;
                default:
                    item.Errors.Add("Dòng " + block.HeaderLine.LineNumber + ": thẻ " + fullTag + " không hợp lệ. Chỉ hỗ trợ {Q1}, {Q2}, {Q3}, {Q4}, {Q5}, {Q8}.");
                    break;
            }

            if (item.QuestionType.HasValue && string.IsNullOrWhiteSpace(item.ContentText))
            {
                item.Errors.Insert(0, "Dòng " + block.HeaderLine.LineNumber + ": thiếu nội dung câu dẫn sau thẻ " + fullTag + ".");
            }

            if (item.IsValid && item.QuestionType.HasValue)
            {
                var validation = strategyFactory.GetStrategy(item.QuestionType.Value)
                    .ValidatePayload(item.OptionsJson, item.AnswerKeyJson);
                if (!validation.IsSuccess)
                {
                    item.Errors.Add(validation.Message);
                }
            }

            return item;
        }

        private static void ParseChoice(QuestionWordImportItem item, List<WordParagraphLine> bodyLines, bool isMultiple)
        {
            if (bodyLines.Count < 4 || bodyLines.Count > 6)
            {
                item.Errors.Add("Dòng " + item.LineNumber + ": câu " + item.Tag + " phải có từ 4 đến 6 phương án (hiện có " + bodyLines.Count + ").");
            }

            var options = new List<ChoiceOptionItem>();
            var correctIds = new List<string>();
            var correctLines = new List<int>();

            for (int i = 0; i < bodyLines.Count; i++)
            {
                var line = bodyLines[i];
                string id = ((char)('A' + i)).ToString();
                int strippedChars = CountChoicePrefixChars(line.RawText);
                string text = (strippedChars > 0 ? line.RawText.Substring(strippedChars) : line.RawText).Trim();

                if (string.IsNullOrWhiteSpace(text))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": phương án " + id + " bị trống.");
                    continue;
                }

                options.Add(new ChoiceOptionItem { Id = id, Text = text });
                if (IsMarkedCorrectOption(line, strippedChars))
                {
                    correctIds.Add(id);
                    correctLines.Add(line.LineNumber);
                }
            }

            if (!isMultiple)
            {
                if (correctIds.Count == 0)
                {
                    item.Errors.Add("Dòng " + item.LineNumber + ": chưa đánh dấu đáp án đúng (in đậm hoặc highlight vàng).");
                }
                else if (correctIds.Count > 1)
                {
                    item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q1} chỉ được có 1 đáp án đúng, nhưng đang đánh dấu " +
                        correctIds.Count + " đáp án (" + string.Join(", ", correctIds) + " tại dòng " + string.Join(", ", correctLines) + ").");
                }
                else
                {
                    item.OptionsJson = JsonConvert.SerializeObject(new ChoiceOptionsPayload { Options = options });
                    item.AnswerKeyJson = JsonConvert.SerializeObject(new SingleChoiceAnswerPayload { SelectedId = correctIds[0] });
                    item.AnswerSummary = "Đáp án: " + correctIds[0] + " (" + options.Count + " phương án)";
                }
            }
            else
            {
                if (correctIds.Count < 2)
                {
                    item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q2} phải có ít nhất 2 đáp án đúng được in đậm hoặc highlight vàng (hiện có " + correctIds.Count + ").");
                }
                else
                {
                    item.OptionsJson = JsonConvert.SerializeObject(new ChoiceOptionsPayload { Options = options });
                    item.AnswerKeyJson = JsonConvert.SerializeObject(new MultipleChoiceAnswerPayload { SelectedIds = correctIds });
                    item.AnswerSummary = "Đáp án: " + string.Join(", ", correctIds) + " (" + options.Count + " phương án)";
                }
            }
        }

        private static void ParseTrueFalse(QuestionWordImportItem item, List<WordParagraphLine> bodyLines)
        {
            if (bodyLines.Count < 4)
            {
                item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q3} phải có tối thiểu 4 nhận định (hiện có " + bodyLines.Count + ").");
            }

            var statements = new List<TrueFalseStatementItem>();
            var answers = new Dictionary<string, bool>();
            var summaryParts = new List<string>();

            for (int i = 0; i < bodyLines.Count; i++)
            {
                var line = bodyLines[i];
                string id = ((char)('a' + i)).ToString();

                bool? value = null;
                string content = null;

                var lead = TrueFalseLeadingPattern.Match(line.TrimmedText);
                if (lead.Success)
                {
                    value = IsTrueMarker(lead.Groups[1].Value);
                    content = lead.Groups[2].Value.Trim();
                }
                else
                {
                    var trail = TrueFalseTrailingPattern.Match(line.TrimmedText);
                    if (trail.Success)
                    {
                        content = trail.Groups[1].Value.Trim();
                        value = IsTrueMarker(trail.Groups[2].Value);
                    }
                }

                if (!value.HasValue)
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": nhận định thiếu nhãn [Đ] hoặc [S].");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(content))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": nội dung nhận định không được để trống.");
                    continue;
                }

                statements.Add(new TrueFalseStatementItem { Id = id, Content = content });
                answers[id] = value.Value;
                summaryParts.Add(id + ":" + (value.Value ? "Đ" : "S"));
            }

            if (item.IsValid)
            {
                item.OptionsJson = JsonConvert.SerializeObject(new TrueFalseOptionsPayload { Statements = statements });
                item.AnswerKeyJson = JsonConvert.SerializeObject(new TrueFalseAnswerPayload { Answers = answers });
                item.AnswerSummary = string.Join(", ", summaryParts);
            }
        }

        private static void ParseFillInBlank(QuestionWordImportItem item, List<WordParagraphLine> bodyLines)
        {
            var blankKeys = new List<string>();
            foreach (Match m in BlankPlaceholderPattern.Matches(item.ContentText ?? string.Empty))
            {
                string key = m.Groups[1].Value;
                if (!blankKeys.Contains(key)) blankKeys.Add(key);
            }

            if (blankKeys.Count == 0)
            {
                item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q4} phải có ít nhất một vị trí trống dạng {{1}}, {{2}} trong câu dẫn.");
            }

            var blankKeySet = new HashSet<string>(blankKeys, StringComparer.Ordinal);
            var filledBlanks = new Dictionary<string, string>(StringComparer.Ordinal);
            var distractors = new List<string>();

            foreach (var line in bodyLines)
            {
                var distMatch = DistractorPattern.Match(line.TrimmedText);
                if (distMatch.Success)
                {
                    string rawDist = distMatch.Groups[1].Value.Trim();
                    if (string.IsNullOrWhiteSpace(rawDist))
                    {
                        item.Errors.Add("Dòng " + line.LineNumber + ": dòng Nhiễu= chưa có phương án nhiễu.");
                        continue;
                    }

                    var parts = rawDist.Split('|');
                    foreach (var part in parts)
                    {
                        string word = part.Trim();
                        if (string.IsNullOrWhiteSpace(word))
                        {
                            item.Errors.Add("Dòng " + line.LineNumber + ": dòng Nhiễu= có mục rỗng giữa các dấu '|'.");
                        }
                        else
                        {
                            distractors.Add(word);
                        }
                    }
                    continue;
                }

                var ansMatch = BlankAnswerPattern.Match(line.TrimmedText);
                if (ansMatch.Success)
                {
                    string key = ansMatch.Groups[1].Value.Trim();
                    string val = ansMatch.Groups[2].Value.Trim();
                    if (string.IsNullOrWhiteSpace(val))
                    {
                        item.Errors.Add("Dòng " + line.LineNumber + ": đáp án cho ô trống {{" + key + "}} không được để trống.");
                        continue;
                    }
                    if (!blankKeySet.Contains(key))
                    {
                        item.Errors.Add("Dòng " + line.LineNumber + ": ô trống {{" + key + "}} không xuất hiện trong câu dẫn.");
                        continue;
                    }
                    if (filledBlanks.ContainsKey(key))
                    {
                        item.Errors.Add("Dòng " + line.LineNumber + ": trùng đáp án cho ô trống {{" + key + "}}.");
                        continue;
                    }

                    filledBlanks[key] = val;
                    continue;
                }

                item.Errors.Add("Dòng " + line.LineNumber + ": không đúng cú pháp '1 = đáp án' hoặc 'Nhiễu=từ 1 | từ 2'.");
            }

            foreach (string key in blankKeys)
            {
                if (!filledBlanks.ContainsKey(key))
                {
                    item.Errors.Add("Dòng " + item.LineNumber + ": thiếu đáp án cho ô trống {{" + key + "}}.");
                }
            }

            if (item.IsValid)
            {
                var wordBank = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in blankKeys)
                {
                    string w = filledBlanks[key];
                    if (seen.Add(w)) wordBank.Add(w);
                }
                foreach (string d in distractors)
                {
                    if (seen.Add(d)) wordBank.Add(d);
                }

                item.OptionsJson = JsonConvert.SerializeObject(new FillInBlankOptionsPayload
                {
                    BlankKeys = blankKeys,
                    WordBank = wordBank
                });
                item.AnswerKeyJson = JsonConvert.SerializeObject(new FillInBlankAnswerPayload
                {
                    FilledBlanks = filledBlanks
                });

                var pairTexts = blankKeys.Select(k => k + "=" + filledBlanks[k]);
                int distractorCount = Math.Max(0, wordBank.Count - blankKeys.Select(k => filledBlanks[k]).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                item.AnswerSummary = string.Join(", ", pairTexts) + (distractorCount > 0 ? " (+" + distractorCount + " nhiễu)" : string.Empty);
            }
        }

        private static void ParseMatching(QuestionWordImportItem item, List<WordParagraphLine> bodyLines)
        {
            var leftCol = new List<MatchingNodeItem>();
            var rightCol = new List<MatchingNodeItem>();
            var pairs = new Dictionary<string, string>();
            var seenLeft = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenRight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int leftIdx = 0;
            int rightIdx = 0;

            foreach (var line in bodyLines)
            {
                var parts = line.TrimmedText.Split('|');
                if (parts.Length != 2)
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": mỗi dòng ghép nối phải có đúng một dấu '|' theo dạng 'Vế trái | Vế phải'.");
                    continue;
                }

                string left = parts[0].Trim();
                string right = parts[1].Trim();

                if (string.IsNullOrWhiteSpace(right))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": thiếu nội dung vế phải sau dấu '|'.");
                    continue;
                }

                if (!seenRight.Add(right))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": nội dung vế phải '" + right + "' bị trùng với dòng trước (gây nhầm lẫn khi chấm điểm ghép nối).");
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(left) && !seenLeft.Add(left))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": nội dung vế trái '" + left + "' bị trùng với dòng trước.");
                    continue;
                }

                rightIdx++;
                string rightId = "R" + rightIdx;
                rightCol.Add(new MatchingNodeItem { Id = rightId, Content = right });

                if (!string.IsNullOrWhiteSpace(left))
                {
                    leftIdx++;
                    string leftId = "L" + leftIdx;
                    leftCol.Add(new MatchingNodeItem { Id = leftId, Content = left });
                    pairs[leftId] = rightId;
                }
            }

            if (leftCol.Count < 2)
            {
                item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q5} phải có tối thiểu 2 cặp ghép nối (hiện có " + leftCol.Count + ").");
            }

            if (item.IsValid)
            {
                item.OptionsJson = JsonConvert.SerializeObject(new MatchingOptionsPayload
                {
                    LeftColumn = leftCol,
                    RightColumn = rightCol
                });
                item.AnswerKeyJson = JsonConvert.SerializeObject(new MatchingAnswerPayload { Pairs = pairs });
                int extraRight = rightCol.Count - leftCol.Count;
                item.AnswerSummary = leftCol.Count + " cặp ghép nối" + (extraRight > 0 ? " (+" + extraRight + " nhiễu cột phải)" : string.Empty);
            }
        }

        private static void ParseOrdering(QuestionWordImportItem item, List<WordParagraphLine> bodyLines)
        {
            if (bodyLines.Count < 3 || bodyLines.Count > 8)
            {
                item.Errors.Add("Dòng " + item.LineNumber + ": câu {Q8} phải có từ 3 đến 8 bước (hiện có " + bodyLines.Count + ").");
            }

            var steps = new List<OrderingItem>();
            var order = new List<string>();
            var seenContents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var line in bodyLines)
            {
                string content = OrderingPrefixPattern.Replace(line.TrimmedText, string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(content))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": nội dung bước sắp xếp không được để trống.");
                    continue;
                }

                if (!seenContents.Add(content))
                {
                    item.Errors.Add("Dòng " + line.LineNumber + ": bước \"" + content + "\" bị trùng nội dung với bước khác.");
                    continue;
                }

                string id = NewOpaqueId();
                steps.Add(new OrderingItem { Id = id, Content = content });
                order.Add(id);
            }

            if (item.IsValid)
            {
                item.OptionsJson = JsonConvert.SerializeObject(new OrderingOptionsPayload { Items = steps });
                item.AnswerKeyJson = JsonConvert.SerializeObject(new OrderingAnswerPayload { Order = order });
                item.AnswerSummary = steps.Count + " bước theo thứ tự đúng";
            }
        }

        public static QuestionWordImportRowResult ToResult(QuestionWordImportItem item)
        {
            string preview = (item.ContentText ?? string.Empty).Replace("\n", " ").Trim();
            if (preview.Length > 140) preview = preview.Substring(0, 140) + "...";

            return new QuestionWordImportRowResult
            {
                QuestionIndex = item.QuestionIndex,
                LineNumber = item.LineNumber,
                Tag = item.Tag,
                QuestionTypeName = item.QuestionType.HasValue ? GetQuestionTypeLabel(item.QuestionType.Value) : "Không hỗ trợ",
                DifficultyName = GetDifficultyLabel(item.Difficulty),
                ContentPreview = preview,
                AnswerSummary = item.AnswerSummary ?? string.Empty,
                Status = item.IsValid ? "valid" : "error",
                Message = item.IsValid ? "Hợp lệ" : string.Join("; ", item.Errors)
            };
        }

        public static byte[] BuildTemplate()
        {
            using (var ms = new MemoryStream())
            {
                using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
                {
                    var main = doc.AddMainDocumentPart();
                    main.Document = new Document(new Body());
                    var body = main.Document.Body;

                    // {Q1} - Đáp án đúng bằng in đậm
                    AddParagraph(body, "{Q1} Thiết bị nào sau đây là thiết bị nhập dữ liệu?");
                    AddParagraph(body, "A. Màn hình");
                    AddParagraph(body, "B. Bàn phím", bold: true);
                    AddParagraph(body, "C. Loa");
                    AddParagraph(body, "D. Máy in");
                    AddParagraph(body, "{G} Bàn phím dùng để nhập dữ liệu vào máy tính.");
                    AddParagraph(body, string.Empty);

                    // {Q1} - Đáp án đúng bằng highlight vàng
                    AddParagraph(body, "{Q1:NB} Phím tắt sao chép văn bản trên Windows là gì?");
                    AddParagraph(body, "A. Ctrl + X");
                    AddParagraph(body, "B. Ctrl + V");
                    AddParagraph(body, "C. Ctrl + C", yellowHighlight: true);
                    AddParagraph(body, "D. Ctrl + Z");
                    AddParagraph(body, string.Empty);

                    // {Q2} - Nhiều lựa chọn đúng
                    AddParagraph(body, "{Q2:TH} Những phần mềm nào sau đây là trình duyệt web?");
                    AddParagraph(body, "A. Google Chrome", bold: true);
                    AddParagraph(body, "B. Microsoft Word");
                    AddParagraph(body, "C. Mozilla Firefox", yellowHighlight: true);
                    AddParagraph(body, "D. Microsoft Paint");
                    AddParagraph(body, string.Empty);

                    // {Q3} - Đúng / Sai
                    AddParagraph(body, "{Q3} Đánh giá các nhận định sau về mạng Internet:");
                    AddParagraph(body, "a) Internet là mạng kết nối các máy tính trên toàn cầu. [Đ]");
                    AddParagraph(body, "b) Chỉ có máy tính để bàn mới truy cập được Internet. [S]");
                    AddParagraph(body, "c) Địa chỉ website thường bắt đầu bằng https:// hoặc http://. [Đ]");
                    AddParagraph(body, "d) Không nên chia sẻ mật khẩu cá nhân cho người lạ trên mạng. [Đ]");
                    AddParagraph(body, string.Empty);

                    // {Q4} - Điền từ kéo thả
                    AddParagraph(body, "{Q4:VD} Thiết bị {{1}} dùng để gõ văn bản, còn {{2}} dùng để điều khiển con trỏ trên màn hình.");
                    AddParagraph(body, "1 = bàn phím");
                    AddParagraph(body, "2 = chuột");
                    AddParagraph(body, "Nhiễu=màn hình | loa | máy chiếu");
                    AddParagraph(body, string.Empty);

                    // {Q5} - Ghép nối cột A - B
                    AddParagraph(body, "{Q5} Ghép mỗi phím tắt với chức năng tương ứng:");
                    AddParagraph(body, "Ctrl + S | Lưu tệp tin");
                    AddParagraph(body, "Ctrl + P | In tài liệu");
                    AddParagraph(body, "Ctrl + Z | Hoàn tác thao tác vừa làm");
                    AddParagraph(body, "| Đóng ứng dụng");
                    AddParagraph(body, string.Empty);

                    // {Q8} - Sắp xếp thứ tự
                    AddParagraph(body, "{Q8} Sắp xếp đúng các bước lưu văn bản mới trong Microsoft Word:");
                    AddParagraph(body, "1. Chọn thẻ File trên thanh công cụ");
                    AddParagraph(body, "2. Chọn lệnh Save As và chọn thư mục lưu");
                    AddParagraph(body, "3. Nhập tên tệp tin cần lưu");
                    AddParagraph(body, "4. Nhấn nút Save để hoàn tất");

                    main.Document.Save();
                }

                return ms.ToArray();
            }
        }

        private static void AddParagraph(Body body, string text, bool bold = false, bool yellowHighlight = false)
        {
            var runProps = new RunProperties();
            if (bold) runProps.Append(new Bold());
            if (yellowHighlight) runProps.Append(new Highlight { Val = HighlightColorValues.Yellow });

            var run = new Run();
            if (bold || yellowHighlight) run.Append(runProps);
            run.Append(new Text(text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve });
            body.Append(new Paragraph(run));
        }

        private static List<WordParagraphLine> ReadParagraphLines(Stream stream)
        {
            var result = new List<WordParagraphLine>();
            using (var doc = WordprocessingDocument.Open(stream, false))
            {
                var body = doc.MainDocumentPart?.Document?.Body;
                if (body == null) throw new InvalidDataException("Missing document body.");

                var boldStyleIds = CollectBoldStyleIds(doc.MainDocumentPart?.StyleDefinitionsPart?.Styles);
                int lineNumber = 0;

                foreach (var para in body.Elements<Paragraph>())
                {
                    lineNumber++;
                    bool paraStyleBold = IsParagraphStyleBold(para, boldStyleIds);
                    bool paraYellowShading = IsYellowShading(para.ParagraphProperties?.Shading);

                    var segments = new List<WordRunSegment>();
                    var rawBuilder = new StringBuilder();

                    foreach (var run in para.Descendants<Run>())
                    {
                        string text = ExtractRunText(run);
                        if (string.IsNullOrEmpty(text)) continue;

                        bool isBold = ResolveRunBold(run.RunProperties, paraStyleBold);
                        bool isYellow = paraYellowShading || IsRunYellowHighlighted(run.RunProperties);

                        rawBuilder.Append(text);
                        segments.Add(new WordRunSegment
                        {
                            Text = text,
                            IsBold = isBold,
                            IsYellowHighlight = isYellow
                        });
                    }

                    string rawText = rawBuilder.ToString();
                    string trimmed = rawText.Trim();
                    bool hasUnsupportedMedia = para.Descendants<Drawing>().Any()
                        || para.Descendants<Picture>().Any()
                        || para.Descendants<EmbeddedObject>().Any();
                    if (string.IsNullOrWhiteSpace(trimmed) && !hasUnsupportedMedia) continue;

                    result.Add(new WordParagraphLine
                    {
                        LineNumber = lineNumber,
                        RawText = rawText,
                        TrimmedText = trimmed,
                        HasUnsupportedMedia = hasUnsupportedMedia,
                        Segments = segments
                    });
                }
            }

            return result;
        }

        private static string ExtractRunText(Run run)
        {
            var sb = new StringBuilder();
            foreach (var child in run.ChildElements)
            {
                if (child is Text t)
                {
                    sb.Append(t.Text);
                }
                else if (child is TabChar)
                {
                    sb.Append(' ');
                }
                else if (child is Break || child is CarriageReturn)
                {
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        private static HashSet<string> CollectBoldStyleIds(Styles styles)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (styles == null) return set;
            foreach (var style in styles.Elements<Style>())
            {
                string id = style.StyleId?.Value;
                if (string.IsNullOrEmpty(id)) continue;
                var b = style.StyleRunProperties?.Bold;
                if (b != null && (b.Val == null || b.Val.Value))
                {
                    set.Add(id);
                }
            }
            return set;
        }

        private static bool IsParagraphStyleBold(Paragraph para, HashSet<string> boldStyleIds)
        {
            string styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
            return !string.IsNullOrEmpty(styleId) && boldStyleIds.Contains(styleId);
        }

        private static bool ResolveRunBold(RunProperties rPr, bool styleBold)
        {
            if (rPr?.Bold != null)
            {
                return rPr.Bold.Val == null || rPr.Bold.Val.Value;
            }
            return styleBold;
        }

        private static bool IsRunYellowHighlighted(RunProperties rPr)
        {
            if (rPr == null) return false;
            var highlight = rPr.Highlight?.Val?.Value;
            if (highlight == HighlightColorValues.Yellow || highlight == HighlightColorValues.DarkYellow)
                return true;

            return IsYellowShading(rPr.Shading);
        }

        private static bool IsYellowShading(Shading shading)
        {
            string fill = shading?.Fill?.Value;
            return IsYellowHexColor(fill);
        }

        internal static bool IsYellowHexColor(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return false;
            hex = hex.Trim().TrimStart('#');
            if (hex.Length != 6) return false;
            if (!int.TryParse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r)) return false;
            if (!int.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g)) return false;
            if (!int.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b)) return false;

            return r >= 200 && g >= 180 && b <= 215 && (r - b) >= 45 && (g - b) >= 30 && Math.Abs(r - g) <= 55;
        }

        private static int CountChoicePrefixChars(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return 0;
            var match = ChoicePrefixPattern.Match(rawText);
            return match.Success ? match.Length : 0;
        }

        private static bool IsMarkedCorrectOption(WordParagraphLine line, int prefixCharsToSkip)
        {
            int skipped = 0;
            int totalLetterOrDigit = 0;
            int boldLetterOrDigit = 0;
            int totalNonWs = 0;
            int boldNonWs = 0;

            foreach (var seg in line.Segments)
            {
                string text = seg.Text ?? string.Empty;
                int start = 0;
                if (skipped < prefixCharsToSkip)
                {
                    int takeSkip = Math.Min(prefixCharsToSkip - skipped, text.Length);
                    skipped += takeSkip;
                    start = takeSkip;
                }

                for (int i = start; i < text.Length; i++)
                {
                    char c = text[i];
                    if (char.IsWhiteSpace(c)) continue;

                    if (seg.IsYellowHighlight) return true;

                    totalNonWs++;
                    if (seg.IsBold) boldNonWs++;

                    if (char.IsLetterOrDigit(c))
                    {
                        totalLetterOrDigit++;
                        if (seg.IsBold) boldLetterOrDigit++;
                    }
                }
            }

            if (totalLetterOrDigit > 0)
                return boldLetterOrDigit == totalLetterOrDigit;

            return totalNonWs > 0 && boldNonWs == totalNonWs;
        }

        private static bool IsTrueMarker(string marker)
        {
            return string.Equals(marker, "Đ", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseDifficulty(string code, out QuestionDifficulty difficulty)
        {
            switch (code)
            {
                case "NB":
                    difficulty = QuestionDifficulty.Easy;
                    return true;
                case "TH":
                    difficulty = QuestionDifficulty.Medium;
                    return true;
                case "VD":
                    difficulty = QuestionDifficulty.Hard;
                    return true;
                case "VDC":
                    difficulty = QuestionDifficulty.VeryHard;
                    return true;
                default:
                    difficulty = QuestionDifficulty.Medium;
                    return false;
            }
        }

        private static string ToSafeHtml(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string encoded = text.Trim()
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
            return encoded.Replace("\r\n", "<br/>").Replace("\n", "<br/>");
        }

        private static string NewOpaqueId()
        {
            var bytes = new byte[6];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static long UncompressedSize(Stream stream)
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
            {
                long total = 0;
                foreach (var entry in zip.Entries)
                {
                    total += entry.Length;
                    if (total > MaxUncompressedBytes) break;
                }
                return total;
            }
        }

        public static string GetQuestionTypeLabel(QuestionType type)
        {
            switch (type)
            {
                case QuestionType.SingleChoice: return "1 lựa chọn đúng";
                case QuestionType.MultipleChoice: return "Nhiều lựa chọn đúng";
                case QuestionType.TrueFalseCluster: return "Đúng / Sai (4 ý)";
                case QuestionType.FillInBlankDragDrop: return "Điền từ kéo thả";
                case QuestionType.Matching: return "Ghép nối cột A - B";
                case QuestionType.Ordering: return "Sắp xếp thứ tự";
                case QuestionType.CloudPractice: return "Thực hành";
                default: return type.ToString();
            }
        }

        public static string GetDifficultyLabel(QuestionDifficulty difficulty)
        {
            switch (difficulty)
            {
                case QuestionDifficulty.Easy: return "Nhận biết";
                case QuestionDifficulty.Medium: return "Thông hiểu";
                case QuestionDifficulty.Hard: return "Vận dụng";
                case QuestionDifficulty.VeryHard: return "Vận dụng cao";
                default: return difficulty.ToString();
            }
        }

        private sealed class QuestionBlock
        {
            public int QuestionIndex { get; set; }
            public WordParagraphLine HeaderLine { get; set; }
            public string TagCode { get; set; }
            public string DifficultyCode { get; set; }
            public string StemText { get; set; }
            public List<WordParagraphLine> BodyLines { get; } = new List<WordParagraphLine>();
        }
    }
}
