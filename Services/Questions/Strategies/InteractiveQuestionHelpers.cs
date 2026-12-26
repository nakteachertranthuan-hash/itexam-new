using System;
using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.QuestionPayloads;
using Newtonsoft.Json;

namespace itexam_v2.Services.Questions.Strategies
{
    /// <summary>
    /// Helper xử lý loại câu hỏi Đúng/Sai (Từ 4 nhận định, mỗi nhận định gán nhãn Đúng hoặc Sai).
    /// </summary>
    public class TrueFalseClusterQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        public QuestionType SupportedType => QuestionType.TrueFalseCluster;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out TrueFalseOptionsPayload options) || options.Statements == null)
                return model_Result<bool>.Fail("Cấu trúc danh sách nhận định Đúng/Sai không hợp lệ.");

            if (options.Statements.Count < 4)
                return model_Result<bool>.Fail("Câu hỏi Đúng/Sai phải có tối thiểu 4 nhận định.");

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out TrueFalseAnswerPayload key) || key.Answers == null)
                return model_Result<bool>.Fail("Cấu trúc đáp án Đúng/Sai không hợp lệ.");

            foreach (var stmt in options.Statements)
            {
                if (string.IsNullOrWhiteSpace(stmt.Id) || string.IsNullOrWhiteSpace(stmt.Content))
                    return model_Result<bool>.Fail("Mã và nội dung nhận định không được để trống.");

                if (!key.Answers.ContainsKey(stmt.Id))
                    return model_Result<bool>.Fail($"Nhận định '{stmt.Id}' chưa được gán nhãn Đúng/Sai.");
            }

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!shuffleOptions || !TryDeserialize(optionsJson, out TrueFalseOptionsPayload payload) || payload.Statements == null)
                return optionsJson;

            ShuffleList(payload.Statements);
            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out TrueFalseAnswerPayload key) || key.Answers == null || key.Answers.Count == 0)
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc Đúng/Sai bị lỗi.");

            var result = new QuestionGradeResult { TotalSubItems = key.Answers.Count };

            if (!QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) || !TryDeserialize(studentAnswerJson, out TrueFalseAnswerPayload student) || student.Answers == null)
                return model_Result<QuestionGradeResult>.Success(result);

            int correctCount = 0;
            foreach (var pair in key.Answers)
            {
                if (student.Answers.TryGetValue(pair.Key, out bool studentChoice) && studentChoice == pair.Value)
                {
                    correctCount++;
                }
            }

            result.CorrectSubItems = correctCount;
            result.IsFullCorrect = (correctCount == key.Answers.Count);
            result.EarnedScore = CalculateScoreByRule(correctCount, key.Answers.Count, maxScore, scoringRule);

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }

    /// <summary>
    /// Helper xử lý loại câu hỏi Điền từ vào chỗ trống (Kéo thả từ ngân hàng từ vào vị trí trống).
    /// </summary>
    public class FillInBlankDragDropHelper : QuestionStrategyBase, IQuestionStrategy
    {
        public QuestionType SupportedType => QuestionType.FillInBlankDragDrop;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out FillInBlankOptionsPayload options) ||
                options.BlankKeys == null || options.WordBank == null)
                return model_Result<bool>.Fail("Cấu trúc câu hỏi điền từ không hợp lệ.");

            if (options.BlankKeys.Count == 0)
                return model_Result<bool>.Fail("Câu hỏi điền từ phải có ít nhất 1 vị trí trống.");

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out FillInBlankAnswerPayload key) || key.FilledBlanks == null)
                return model_Result<bool>.Fail("Cấu trúc đáp án điền từ không hợp lệ.");

            var wordBankSet = new HashSet<string>(options.WordBank.Select(w => w.Trim()), StringComparer.OrdinalIgnoreCase);

            foreach (var blankKey in options.BlankKeys)
            {
                if (!key.FilledBlanks.TryGetValue(blankKey, out string correctWord) || string.IsNullOrWhiteSpace(correctWord))
                    return model_Result<bool>.Fail($"Vị trí trống '{blankKey}' chưa có đáp án đúng.");

                if (!wordBankSet.Contains(correctWord.Trim()))
                    return model_Result<bool>.Fail($"Từ đáp án '{correctWord}' phải nằm trong ngân hàng từ kéo thả (WordBank).");
            }

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!shuffleOptions || !TryDeserialize(optionsJson, out FillInBlankOptionsPayload payload) || payload.WordBank == null)
                return optionsJson;

            // Luôn trộn thứ tự các từ trong ngân hàng từ kéo thả để học sinh không đoán theo thứ tự
            ShuffleList(payload.WordBank);
            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out FillInBlankAnswerPayload key) || key.FilledBlanks == null || key.FilledBlanks.Count == 0)
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc câu điền từ bị lỗi.");

            var result = new QuestionGradeResult { TotalSubItems = key.FilledBlanks.Count };

            if (!QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) || !TryDeserialize(studentAnswerJson, out FillInBlankAnswerPayload student) || student.FilledBlanks == null)
                return model_Result<QuestionGradeResult>.Success(result);

            int correctCount = 0;
            foreach (var pair in key.FilledBlanks)
            {
                if (student.FilledBlanks.TryGetValue(pair.Key, out string studentWord) &&
                    !string.IsNullOrWhiteSpace(studentWord) &&
                    string.Equals(pair.Value.Trim(), studentWord.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    correctCount++;
                }
            }

            result.CorrectSubItems = correctCount;
            result.IsFullCorrect = (correctCount == key.FilledBlanks.Count);
            result.EarnedScore = CalculateScoreByRule(correctCount, key.FilledBlanks.Count, maxScore, scoringRule);

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }

    /// <summary>
    /// Helper xử lý loại câu hỏi Ghép nối (Ghép từng cặp giá trị đúng giữa Cột A và Cột B).
    /// </summary>
    public class MatchingQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        public QuestionType SupportedType => QuestionType.Matching;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out MatchingOptionsPayload options) ||
                options.LeftColumn == null || options.RightColumn == null)
                return model_Result<bool>.Fail("Cấu trúc 2 cột ghép nối không hợp lệ.");

            if (options.LeftColumn.Count < 2 || options.RightColumn.Count < options.LeftColumn.Count)
                return model_Result<bool>.Fail("Câu hỏi ghép nối phải có tối thiểu 2 cặp và số lượng cột phải không nhỏ hơn cột trái.");

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out MatchingAnswerPayload key) || key.Pairs == null)
                return model_Result<bool>.Fail("Cấu trúc đáp án ghép nối không hợp lệ.");

            var rightIds = new HashSet<string>(options.RightColumn.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);

            foreach (var leftItem in options.LeftColumn)
            {
                if (!key.Pairs.TryGetValue(leftItem.Id, out string targetRightId) || string.IsNullOrWhiteSpace(targetRightId))
                    return model_Result<bool>.Fail($"Mục '{leftItem.Id}' ở cột trái chưa được ghép với đáp án cột phải.");

                if (!rightIds.Contains(targetRightId))
                    return model_Result<bool>.Fail($"Mã đáp án cột phải '{targetRightId}' không tồn tại.");
            }

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!TryDeserialize(optionsJson, out MatchingOptionsPayload payload) || payload.RightColumn == null)
                return optionsJson;

            // Với câu ghép nối, luôn đảo vị trí cột bên phải (và đảo cột trái nếu bật trộn) để 2 cột không nằm ngang hàng sẵn
            ShuffleList(payload.RightColumn);
            if (shuffleOptions && payload.LeftColumn != null)
            {
                ShuffleList(payload.LeftColumn);
            }

            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out MatchingAnswerPayload key) || key.Pairs == null || key.Pairs.Count == 0)
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc câu ghép nối bị lỗi.");

            var result = new QuestionGradeResult { TotalSubItems = key.Pairs.Count };

            if (!QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) || !TryDeserialize(studentAnswerJson, out MatchingAnswerPayload student) || student.Pairs == null)
                return model_Result<QuestionGradeResult>.Success(result);

            int correctCount = 0;
            foreach (var pair in key.Pairs)
            {
                if (student.Pairs.TryGetValue(pair.Key, out string studentRightId) &&
                    !string.IsNullOrWhiteSpace(studentRightId) &&
                    string.Equals(pair.Value.Trim(), studentRightId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    correctCount++;
                }
            }

            result.CorrectSubItems = correctCount;
            result.IsFullCorrect = (correctCount == key.Pairs.Count);
            result.EarnedScore = CalculateScoreByRule(correctCount, key.Pairs.Count, maxScore, scoringRule);

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }

    /// <summary>
    /// Helper xử lý loại câu hỏi Sắp xếp thứ tự (3 - 8 bước văn bản, học sinh sắp lại đúng trình tự).
    /// </summary>
    public class OrderingQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        internal const int MinItems = 3;
        internal const int MaxItems = 8;

        public QuestionType SupportedType => QuestionType.Ordering;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out OrderingOptionsPayload options) || options.Items == null)
                return model_Result<bool>.Fail("Cấu trúc danh sách bước sắp xếp không hợp lệ.");

            if (options.Items.Count < MinItems || options.Items.Count > MaxItems)
                return model_Result<bool>.Fail($"Câu sắp xếp thứ tự phải có từ {MinItems} đến {MaxItems} bước.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var contents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in options.Items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Content))
                    return model_Result<bool>.Fail("Mã và nội dung từng bước không được để trống.");

                if (!ids.Add(item.Id))
                    return model_Result<bool>.Fail("Mã các bước sắp xếp bị trùng nhau.");

                if (!contents.Add(item.Content.Trim()))
                    return model_Result<bool>.Fail($"Bước \"{item.Content.Trim()}\" bị trùng nội dung với bước khác.");
            }

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out OrderingAnswerPayload key) || key.Order == null)
                return model_Result<bool>.Fail("Cấu trúc đáp án sắp xếp thứ tự không hợp lệ.");

            if (!key.Order.SequenceEqual(options.Items.Select(i => i.Id), StringComparer.Ordinal))
                return model_Result<bool>.Fail("Thứ tự đúng phải gồm đủ các bước, đúng theo trình tự đã nhập.");

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!TryDeserialize(optionsJson, out OrderingOptionsPayload payload) || payload.Items == null)
                return optionsJson;

            // Thứ tự gốc chính là đáp án nên luôn trộn (kể cả khi tắt trộn phương án).
            // Trộn đều, không loại trừ thứ tự đúng: loại trừ sẽ để lộ đáp án khi học sinh tải lại trang nhiều lần.
            ShuffleList(payload.Items);

            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out OrderingAnswerPayload key) || key.Order == null || key.Order.Count == 0)
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc câu sắp xếp bị lỗi.");

            var result = new QuestionGradeResult { TotalSubItems = key.Order.Count };

            // Chưa thao tác hoặc thứ tự không phải hoán vị đầy đủ của các bước thì xem như chưa trả lời
            if (!QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) || !TryDeserialize(studentAnswerJson, out OrderingAnswerPayload student) || student.Order == null ||
                student.Order.Count != key.Order.Count ||
                !new HashSet<string>(student.Order, StringComparer.Ordinal).SetEquals(key.Order))
                return model_Result<QuestionGradeResult>.Success(result);

            int correctCount = key.Order.Where((id, index) => string.Equals(id, student.Order[index], StringComparison.Ordinal)).Count();

            var rule = scoringRule == QuestionScoringRule.AllOrNothing ? QuestionScoringRule.AllOrNothing : QuestionScoringRule.PartialEqual;
            result.CorrectSubItems = correctCount;
            result.IsFullCorrect = (correctCount == key.Order.Count);
            result.EarnedScore = CalculateScoreByRule(correctCount, key.Order.Count, maxScore, rule);

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }
}
