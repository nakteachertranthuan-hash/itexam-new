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
    /// Helper xử lý loại câu hỏi 1 lựa chọn đúng (4 - 6 phương án).
    /// </summary>
    public class SingleChoiceQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        public QuestionType SupportedType => QuestionType.SingleChoice;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out ChoiceOptionsPayload options) || options.Options == null)
                return model_Result<bool>.Fail("Cấu trúc danh sách lựa chọn không hợp lệ.");

            if (options.Options.Count < 4 || options.Options.Count > 6)
                return model_Result<bool>.Fail("Câu hỏi 1 lựa chọn phải có từ 4 đến 6 phương án.");

            if (options.Options.Any(o => string.IsNullOrWhiteSpace(o.Id) || string.IsNullOrWhiteSpace(o.Text)))
                return model_Result<bool>.Fail("Mã và nội dung của từng phương án không được để trống.");

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out SingleChoiceAnswerPayload answer) || string.IsNullOrWhiteSpace(answer.SelectedId))
                return model_Result<bool>.Fail("Chưa chỉ định đáp án đúng cho câu hỏi.");

            bool exists = options.Options.Any(o => string.Equals(o.Id, answer.SelectedId, StringComparison.OrdinalIgnoreCase));
            if (!exists)
                return model_Result<bool>.Fail("Đáp án đúng không nằm trong danh sách các phương án lựa chọn.");

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!shuffleOptions || !TryDeserialize(optionsJson, out ChoiceOptionsPayload payload) || payload.Options == null)
                return optionsJson;

            ShuffleList(payload.Options);
            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out SingleChoiceAnswerPayload key) || string.IsNullOrWhiteSpace(key.SelectedId))
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc của câu hỏi bị lỗi.");

            var result = new QuestionGradeResult { TotalSubItems = 1 };

            if (QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) && TryDeserialize(studentAnswerJson, out SingleChoiceAnswerPayload student) &&
                !string.IsNullOrWhiteSpace(student.SelectedId) &&
                string.Equals(key.SelectedId.Trim(), student.SelectedId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                result.IsFullCorrect = true;
                result.CorrectSubItems = 1;
                result.EarnedScore = maxScore;
            }

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }

    /// <summary>
    /// Helper xử lý loại câu hỏi Nhiều lựa chọn đúng (4 - 6 phương án, chọn từ 2 đáp án đúng trở lên).
    /// </summary>
    public class MultipleChoiceQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        public QuestionType SupportedType => QuestionType.MultipleChoice;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !QuestionJson.KeyMatchesOptions(SupportedType, optionsJson, answerKeyJson))
                return model_Result<bool>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");
            if (!TryDeserialize(optionsJson, out ChoiceOptionsPayload options) || options.Options == null)
                return model_Result<bool>.Fail("Cấu trúc danh sách lựa chọn không hợp lệ.");

            if (options.Options.Count < 4 || options.Options.Count > 6)
                return model_Result<bool>.Fail("Câu hỏi nhiều lựa chọn phải có từ 4 đến 6 phương án.");

            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out MultipleChoiceAnswerPayload answer) || answer.SelectedIds == null)
                return model_Result<bool>.Fail("Cấu trúc đáp án đúng không hợp lệ.");

            var distinctKeys = answer.SelectedIds
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctKeys.Count < 2)
                return model_Result<bool>.Fail("Câu hỏi nhiều lựa chọn phải có ít nhất 2 đáp án đúng.");

            var validOptionIds = new HashSet<string>(options.Options.Select(o => o.Id), StringComparer.OrdinalIgnoreCase);
            if (distinctKeys.Any(k => !validOptionIds.Contains(k)))
                return model_Result<bool>.Fail("Có đáp án đúng không khớp với mã phương án trong câu hỏi.");

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!shuffleOptions || !TryDeserialize(optionsJson, out ChoiceOptionsPayload payload) || payload.Options == null)
                return optionsJson;

            ShuffleList(payload.Options);
            return JsonConvert.SerializeObject(payload);
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            if (!QuestionJson.ValidKey(answerKeyJson, SupportedType) || !TryDeserialize(answerKeyJson, out MultipleChoiceAnswerPayload key) || key.SelectedIds == null || !key.SelectedIds.Any())
                return model_Result<QuestionGradeResult>.Fail("Dữ liệu đáp án gốc của câu hỏi bị lỗi.");

            var correctSet = new HashSet<string>(key.SelectedIds.Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
            var result = new QuestionGradeResult { TotalSubItems = correctSet.Count };

            if (!QuestionJson.ValidStudentAnswerFor(studentAnswerJson, SupportedType) || !TryDeserialize(studentAnswerJson, out MultipleChoiceAnswerPayload student) || student.SelectedIds == null || !student.SelectedIds.Any())
                return model_Result<QuestionGradeResult>.Success(result);

            var studentSet = new HashSet<string>(
                student.SelectedIds.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (correctSet.SetEquals(studentSet))
            {
                result.IsFullCorrect = true;
                result.CorrectSubItems = correctSet.Count;
                result.EarnedScore = maxScore;
                return model_Result<QuestionGradeResult>.Success(result);
            }

            // Chống gian lận: Nếu học sinh tích chọn thừa các đáp án sai, mỗi đáp án sai sẽ trừ đi 1 đáp án đúng tương ứng
            int rightPicks = studentSet.Count(x => correctSet.Contains(x));
            int wrongPicks = studentSet.Count(x => !correctSet.Contains(x));
            int effectiveCorrect = Math.Max(0, rightPicks - wrongPicks);

            result.CorrectSubItems = effectiveCorrect;
            result.EarnedScore = CalculateScoreByRule(effectiveCorrect, correctSet.Count, maxScore, scoringRule);

            return model_Result<QuestionGradeResult>.Success(result);
        }
    }
}