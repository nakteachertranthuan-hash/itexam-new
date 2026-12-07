using System;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;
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
            if (!isTrueFalse && questionType != QuestionType.SingleChoice && questionType != QuestionType.MultipleChoice)
                return optionsJson ?? "{}";

            JObject payload;
            try
            {
                payload = JsonConvert.DeserializeObject<JObject>(optionsJson ?? "{}", ScriptJsonSettings);
            }
            catch (JsonException)
            {
                return "{}";
            }

            var items = payload?[isTrueFalse ? "statements" : "options"] as JArray;
            if (items != null)
            {
                string textProperty = isTrueFalse ? "content" : "text";
                for (int i = 0; i < items.Count; i++)
                {
                    if (!(items[i] is JObject item))
                        continue;

                    string text = item.Value<string>(textProperty)
                        ?? (isTrueFalse ? item.Value<string>("text") : null) ?? string.Empty;
                    var match = EmbeddedLabel.Match(text);
                    if (match.Success && string.Equals(match.Groups[1].Value, item.Value<string>("id"), StringComparison.OrdinalIgnoreCase))
                        text = text.Substring(match.Length);

                    item[textProperty] = PositionLabel(i, isTrueFalse ? 'a' : 'A') + (isTrueFalse ? ") " : ". ") + text;
                }
            }

            return JsonConvert.SerializeObject(payload ?? new JObject(), ScriptJsonSettings);
        }

        private static string PositionLabel(int index, char firstLetter)
        {
            var label = string.Empty;
            for (; index >= 0; index = index / 26 - 1)
                label = (char)(firstLetter + index % 26) + label;
            return label;
        }
    }
}
