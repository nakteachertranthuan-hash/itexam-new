using System;
using System.Collections.Generic;
using System.Linq;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Questions
{
    /// <summary>
    /// Lớp cơ sở cung cấp các hàm dùng chung: giải mã JSON an toàn, trộn mảng Fisher-Yates và tính điểm theo quy tắc.
    /// </summary>
    public abstract class QuestionStrategyBase
    {
        [ThreadStatic]
        private static Random _localRandom;

        private static Random RandomInstance =>
            _localRandom ?? (_localRandom = new Random(Guid.NewGuid().GetHashCode()));

        /// <summary>
        /// Chuyển đổi chuỗi JSON sang đối tượng C# an toàn, không ném Exception làm gián đoạn luồng chấm bài.
        /// </summary>
        protected bool TryDeserialize<T>(string json, out T result) where T : class
        {
            result = null;
            if (!QuestionJson.TryReadObject(json, QuestionJson.MaxOptionsLength, out var parsed))
            {
                return false;
            }

            try
            {
                result = parsed.ToObject<T>(JsonSerializer.Create(new JsonSerializerSettings
                { TypeNameHandling = TypeNameHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore, DateParseHandling = DateParseHandling.None, MaxDepth = 8 }));
                return result != null;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Thuật toán trộn ngẫu nhiên danh sách (Fisher-Yates Shuffle).
        /// </summary>
        protected void ShuffleList<T>(IList<T> list)
        {
            if (list == null || list.Count <= 1) return;

            for (int i = list.Count - 1; i > 0; i--)
            {
                int swapIndex = RandomInstance.Next(i + 1);
                T temp = list[i];
                list[i] = list[swapIndex];
                list[swapIndex] = temp;
            }
        }

        /// <summary>Project only display-safe fields before applying the original shuffle policy.</summary>
        protected string BuildClientDisplayOptionsJson(QuestionType type, string optionsJson, bool shuffleOptions)
        {
            var safe = QuestionJson.ProjectDisplayOptions(type, optionsJson);
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice:
                    if (shuffleOptions) ShuffleDisplayArray(safe, "options");
                    break;
                case QuestionType.TrueFalseCluster:
                    if (shuffleOptions) ShuffleDisplayArray(safe, "statements");
                    break;
                case QuestionType.FillInBlankDragDrop:
                    if (shuffleOptions) ShuffleDisplayArray(safe, "wordBank");
                    break;
                case QuestionType.Matching:
                    ShuffleDisplayArray(safe, "rightColumn");
                    if (shuffleOptions) ShuffleDisplayArray(safe, "leftColumn");
                    break;
                case QuestionType.Ordering:
                    // Original option order is the correct sequence. Always shuffle,
                    // and never fall back to raw stored JSON when parsing fails.
                    ShuffleDisplayArray(safe, "items");
                    break;
            }
            return QuestionJson.SerializeDisplayOptions(safe);
        }

        private void ShuffleDisplayArray(JObject safe, string field)
        {
            if (!(safe[field] is JArray array)) return;
            var detachedItems = array.Select(item => item.DeepClone()).ToList();
            ShuffleList(detachedItems);
            safe[field] = new JArray(detachedItems);
        }

        /// <summary>
        /// Tính điểm thành phần dựa trên QuestionScoringRule (Toàn phần, Chia đều, hoặc Lũy tiến).
        /// </summary>
        protected decimal CalculateScoreByRule(
            int correctCount,
            int totalCount,
            decimal maxScore,
            QuestionScoringRule rule)
        {
            if (totalCount <= 0 || correctCount <= 0 || maxScore <= 0)
            {
                return 0m;
            }

            if (correctCount >= totalCount)
            {
                return maxScore;
            }

            switch (rule)
            {
                case QuestionScoringRule.AllOrNothing:
                    return 0m;

                case QuestionScoringRule.PartialProgressive:
                    // Áp dụng chuẩn thang điểm lũy tiến cho câu 4 ý (1 ý: 10%, 2 ý: 25%, 3 ý: 50%, 4 ý: 100%)
                    if (totalCount == 4)
                    {
                        if (correctCount == 1) return Math.Round(maxScore * 0.10m, 3);
                        if (correctCount == 2) return Math.Round(maxScore * 0.25m, 3);
                        if (correctCount == 3) return Math.Round(maxScore * 0.50m, 3);
                    }
                    // Nếu tổng số ý khác 4 thì rơi về chia đều
                    return Math.Round(maxScore * ((decimal)correctCount / totalCount), 3);

                case QuestionScoringRule.PartialEqual:
                default:
                    return Math.Round(maxScore * ((decimal)correctCount / totalCount), 3);
            }
        }
    }
}