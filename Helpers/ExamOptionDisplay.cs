using System;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Helpers
{
    public static class ExamOptionDisplay
    {
        private static readonly Regex EmbeddedLabel = new Regex(@"^\s*([A-Za-z]+)[.)]\s+", RegexOptions.Compiled);
        private static readonly JsonSerializerSettings ScriptJsonSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            StringEscapeHandling = StringEscapeHandling.EscapeHtml
        };

        public static string FormatJson(QuestionType questionType, string optionsJson)
        {
            bool isTrueFalse = questionType == QuestionType.TrueFalseCluster;
            if (!QuestionJson.TryReadObject(optionsJson, QuestionJson.MaxOptionsLength, out var payload))
                return "{}";
            if (!isTrueFalse && questionType != QuestionType.SingleChoice && questionType != QuestionType.MultipleChoice)
                return JsonConvert.SerializeObject(payload, ScriptJsonSettings);

            var items = payload?[isTrueFalse ? "statements" : "options"] as JArray;
            if (items != null)
            {
                string textProperty = isTrueFalse ? "content" : "text";
                for (int i = 0; i < items.Count; i++)
                {
                    if (!(items[i] is JObject item))
                        continue;

                    string text = TextValue(item[textProperty])
                        ?? (isTrueFalse ? TextValue(item["text"]) : null) ?? string.Empty;
                    var match = EmbeddedLabel.Match(text);
                    if (match.Success && string.Equals(match.Groups[1].Value, TextValue(item["id"]), StringComparison.OrdinalIgnoreCase))
                        text = text.Substring(match.Length);

                    item[textProperty] = PositionLabel(i, isTrueFalse ? 'a' : 'A') + (isTrueFalse ? ") " : ". ") + text;
                }
            }

            return JsonConvert.SerializeObject(payload ?? new JObject(), ScriptJsonSettings);
        }

        public static string FormatObjectJson(string raw, bool nullWhenInvalid = false)
        {
            return QuestionJson.TryReadObject(raw, QuestionJson.MaxOptionsLength, out var parsed)
                ? JsonConvert.SerializeObject(parsed, ScriptJsonSettings)
                : nullWhenInvalid ? "null" : "{}";
        }

        public static string FormatStoredStudentAnswerJson(QuestionType type, string raw, out bool needsReview)
        {
            var status = QuestionJson.ReadStoredAnswer(raw, type, out var safe);
            needsReview = status == QuestionJson.StoredAnswerKind.Ambiguous;
            return FormatObjectJson(safe, true);
        }

        private static string TextValue(JToken token) => token?.Type == JTokenType.String ? (string)token : null;

        private static string PositionLabel(int index, char firstLetter)
        {
            var label = string.Empty;
            for (; index >= 0; index = index / 26 - 1)
                label = (char)(firstLetter + index % 26) + label;
            return label;
        }
    }
}
