using System;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.QuestionPayloads;
using Newtonsoft.Json;

namespace itexam_v2.Services.Questions.Strategies
{
    /// <summary>
    /// Câu thực hành (Google Docs/Sheets/Slides hoặc draw.io): không tự chấm, điểm do giáo viên chấm tay.
    /// </summary>
    public class CloudPracticeQuestionHelper : QuestionStrategyBase, IQuestionStrategy
    {
        internal const int MaxRubricLength = 4000;
        private static readonly Regex DriveFileId = new Regex("^[A-Za-z0-9_-]{10,200}$", RegexOptions.CultureInvariant);

        public QuestionType SupportedType => QuestionType.CloudPractice;

        public model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson)
        {
            if (!QuestionJson.ValidAuthoringOptions(SupportedType, optionsJson) ||
                !TryDeserialize(optionsJson, out CloudPracticeOptionsPayload options) ||
                !Enum.IsDefined(typeof(WorkspaceAppType), options.AppType))
                return model_Result<bool>.Fail("Vui lòng chọn ứng dụng thực hành (Docs, Sheets, Slides hoặc draw.io).");

            string templateId = options.TemplateFileId?.Trim();
            if (!string.IsNullOrEmpty(templateId))
            {
                if (options.AppType == WorkspaceAppType.DrawIO)
                    return model_Result<bool>.Fail("Câu draw.io không dùng tệp mẫu Google Drive.");
                if (!DriveFileId.IsMatch(templateId))
                    return model_Result<bool>.Fail("Mã tệp mẫu Google Drive không hợp lệ.");
            }

            if (!string.IsNullOrWhiteSpace(answerKeyJson) && answerKeyJson.Trim() != "{}")
            {
                if (!QuestionJson.ValidPracticeKey(answerKeyJson) || !TryDeserialize(answerKeyJson, out CloudPracticeAnswerKeyPayload key))
                    return model_Result<bool>.Fail("Tiêu chí chấm không hợp lệ.");
                if ((key.Rubric ?? string.Empty).Length > MaxRubricLength)
                    return model_Result<bool>.Fail($"Tiêu chí chấm không vượt quá {MaxRubricLength} ký tự.");
            }

            return model_Result<bool>.Success(true);
        }

        public string BuildClientOptionsJson(string optionsJson, bool shuffleOptions)
        {
            if (!TryDeserialize(optionsJson, out CloudPracticeOptionsPayload options))
                return "{}";
            return JsonConvert.SerializeObject(new { appType = (int)options.AppType });
        }

        public model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule)
        {
            return model_Result<QuestionGradeResult>.Success(new QuestionGradeResult
            {
                IsFullCorrect = false,
                EarnedScore = 0m,
                CorrectSubItems = 0,
                TotalSubItems = 1,
                RequiresManualGrading = true
            });
        }

        internal static bool TryReadOptions(string optionsJson, out CloudPracticeOptionsPayload options)
        {
            options = null;
            try
            {
                if (!QuestionJson.TryReadObject(optionsJson, QuestionJson.MaxOptionsLength, out var parsed) ||
                    parsed.GetValue("appType", StringComparison.OrdinalIgnoreCase)?.Type != Newtonsoft.Json.Linq.JTokenType.Integer)
                    return false;
                options = parsed.ToObject<CloudPracticeOptionsPayload>(JsonSerializer.Create(new JsonSerializerSettings
                    { TypeNameHandling = TypeNameHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore }));
            }
            catch (JsonException)
            {
                return false;
            }
            return options != null && Enum.IsDefined(typeof(WorkspaceAppType), options.AppType);
        }
    }
}
