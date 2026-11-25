using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Exams
{
    internal static class ExamQuestionMatrix
    {
        internal const int MaxLength = 500;

        private static readonly HashSet<QuestionType> DrawableTypes = new HashSet<QuestionType>
        {
            QuestionType.SingleChoice,
            QuestionType.MultipleChoice,
            QuestionType.TrueFalseCluster,
            QuestionType.FillInBlankDragDrop,
            QuestionType.Matching,
            QuestionType.Ordering,
            QuestionType.CloudPractice
        };

        internal static bool TryParse(string json, out Dictionary<QuestionType, int> counts)
        {
            counts = null;
            if (string.IsNullOrWhiteSpace(json))
                return true;
            if (json.Length > MaxLength)
                return false;

            var parsed = new Dictionary<QuestionType, int>();
            try
            {
                var matrix = JObject.Parse(json, new JsonLoadSettings
                {
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                });
                foreach (var entry in matrix.Properties())
                {
                    if (!int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int type) ||
                        !DrawableTypes.Contains((QuestionType)type) ||
                        parsed.ContainsKey((QuestionType)type) || entry.Value.Type != JTokenType.Integer ||
                        !int.TryParse(entry.Value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ||
                        count < 0)
                        return false;

                    parsed.Add((QuestionType)type, count);
                }
            }
            catch (JsonException)
            {
                return false;
            }

            if (!parsed.Values.Any(count => count > 0))
                return false;
            counts = parsed;
            return true;
        }


        internal static string Serialize(Dictionary<QuestionType, int> counts)
        {
            return JsonConvert.SerializeObject(counts.OrderBy(entry => entry.Key)
                .ToDictionary(entry => ((int)entry.Key).ToString(CultureInfo.InvariantCulture), entry => entry.Value));
        }

        internal static int GetEffectiveCount(string json, int poolCount, IEnumerable<QuestionType> activeTypes)
        {
            if (!TryParse(json, out var counts) || counts == null)
                return poolCount;

            return activeTypes.GroupBy(type => type)
                .Sum(group => counts.TryGetValue(group.Key, out int count) ? System.Math.Min(count, group.Count()) : 0);
        }

        internal static bool LosingQuestionBreaksQuota(string json, QuestionType oldType, int availableOfOldType)
        {
            return TryParse(json, out var counts) && counts != null &&
                counts.TryGetValue(oldType, out int quota) && quota > 0 && availableOfOldType <= quota;
        }
    }
}
