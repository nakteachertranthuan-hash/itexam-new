using System.Collections.Generic;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;

namespace itexam_v2.Models.QuestionPayloads
{
    /// <summary>
    /// Kết quả chấm điểm của một câu hỏi do các QuestionHelper trả về.
    /// </summary>
    public class QuestionGradeResult
    {
        public bool IsFullCorrect { get; set; }
        public decimal EarnedScore { get; set; }
        public int CorrectSubItems { get; set; }
        public int TotalSubItems { get; set; }

        /// <summary>
        /// Câu không tự chấm được (thực hành): điểm 0 tạm thời, chờ giáo viên chấm tay.
        /// </summary>
        public bool RequiresManualGrading { get; set; }
    }

    // =========================================================================
    // 7. CÂU HỎI THỰC HÀNH (CloudPractice)
    // =========================================================================
    public class CloudPracticeOptionsPayload
    {
        [JsonProperty("appType")]
        public WorkspaceAppType AppType { get; set; }

        [JsonProperty("templateFileId")]
        public string TemplateFileId { get; set; }
    }

    public class CloudPracticeAnswerKeyPayload
    {
        [JsonProperty("rubric")]
        public string Rubric { get; set; }
    }

    // =========================================================================
    // 1 & 2. CÂU HỎI 1 LỰA CHỌN ĐÚNG (SingleChoice) & NHIỀU LỰA CHỌN (MultipleChoice)
    // =========================================================================

    public class ChoiceOptionItem
    {
        [JsonProperty("id")]
        public string Id { get; set; } // Ví dụ: "A", "B", "C", "D", "E", "F"

        [JsonProperty("text")]
        public string Text { get; set; }
    }

    /// <summary>
    /// Cấu trúc OptionsJson cho SingleChoice và MultipleChoice (4 - 6 phương án).
    /// </summary>
    public class ChoiceOptionsPayload
    {
        [JsonProperty("options")]
        public List<ChoiceOptionItem> Options { get; set; } = new List<ChoiceOptionItem>();
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho SingleChoice.
    /// </summary>
    public class SingleChoiceAnswerPayload
    {
        [JsonProperty("selectedId")]
        public string SelectedId { get; set; }
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho MultipleChoice.
    /// </summary>
    public class MultipleChoiceAnswerPayload
    {
        [JsonProperty("selectedIds")]
        public List<string> SelectedIds { get; set; } = new List<string>();
    }

    // =========================================================================
    // 3. CÂU HỎI ĐÚNG / SAI CHÙM 4 NHẬN ĐỊNH (TrueFalseCluster)
    // =========================================================================

    public class TrueFalseStatementItem
    {
        [JsonProperty("id")]
        public string Id { get; set; } // Ví dụ: "a", "b", "c", "d"

        [JsonProperty("content")]
        public string Content { get; set; }
    }

    /// <summary>
    /// Cấu trúc OptionsJson cho câu Đúng/Sai (gồm 4 nhận định).
    /// </summary>
    public class TrueFalseOptionsPayload
    {
        [JsonProperty("statements")]
        public List<TrueFalseStatementItem> Statements { get; set; } = new List<TrueFalseStatementItem>();
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho câu Đúng/Sai.
    /// Lưu cặp: Mã nhận định ("a", "b", "c", "d") -> Giá trị True/False.
    /// </summary>
    public class TrueFalseAnswerPayload
    {
        [JsonProperty("answers")]
        public Dictionary<string, bool> Answers { get; set; } = new Dictionary<string, bool>();
    }

    // =========================================================================
    // 4. CÂU HỎI ĐIỀN TỪ VÀO CHỖ TRỐNG KÉO THẢ (FillInBlankDragDrop)
    // =========================================================================

    /// <summary>
    /// Cấu trúc OptionsJson cho câu Kéo thả từ vào chỗ trống.
    /// Trong ContentHtml của câu hỏi sẽ đánh dấu vị trí trống dạng {{1}}, {{2}}...
    /// </summary>
    public class FillInBlankOptionsPayload
    {
        [JsonProperty("blankKeys")]
        public List<string> BlankKeys { get; set; } = new List<string>(); // Ví dụ: ["1", "2"]

        [JsonProperty("wordBank")]
        public List<string> WordBank { get; set; } = new List<string>(); // Ngân hàng từ để kéo thả (gồm cả từ đúng và từ nhiễu)
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho câu Điền từ.
    /// Lưu cặp: Vị trí trống ("1", "2") -> Từ được thả vào.
    /// </summary>
    public class FillInBlankAnswerPayload
    {
        [JsonProperty("filledBlanks")]
        public Dictionary<string, string> FilledBlanks { get; set; } = new Dictionary<string, string>();
    }

    // =========================================================================
    // 5. CÂU HỎI GHÉP NỐI CẶP GIÁ TRỊ (Matching)
    // =========================================================================

    public class MatchingNodeItem
    {
        [JsonProperty("id")]
        public string Id { get; set; } // Cột A: "L1", "L2"... | Cột B: "R1", "R2"...

        [JsonProperty("content")]
        public string Content { get; set; }
    }

    /// <summary>
    /// Cấu trúc OptionsJson cho câu Ghép nối (Cột trái và Cột phải).
    /// </summary>
    public class MatchingOptionsPayload
    {
        [JsonProperty("leftColumn")]
        public List<MatchingNodeItem> LeftColumn { get; set; } = new List<MatchingNodeItem>();

        [JsonProperty("rightColumn")]
        public List<MatchingNodeItem> RightColumn { get; set; } = new List<MatchingNodeItem>();
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho câu Ghép nối.
    /// Lưu cặp: Mã cột trái (LeftId) -> Mã cột phải (RightId).
    /// </summary>
    public class MatchingAnswerPayload
    {
        [JsonProperty("pairs")]
        public Dictionary<string, string> Pairs { get; set; } = new Dictionary<string, string>();
    }

    // =========================================================================
    // 8. CÂU HỎI SẮP XẾP THỨ TỰ (Ordering)
    // =========================================================================

    public class OrderingItem
    {
        [JsonProperty("id")]
        public string Id { get; set; } // Mã ngẫu nhiên, không tiết lộ vị trí đúng

        [JsonProperty("content")]
        public string Content { get; set; }
    }

    /// <summary>
    /// Cấu trúc OptionsJson cho câu Sắp xếp thứ tự (3 - 8 bước, lưu theo thứ tự đúng; luôn được trộn khi giao đề).
    /// </summary>
    public class OrderingOptionsPayload
    {
        [JsonProperty("items")]
        public List<OrderingItem> Items { get; set; } = new List<OrderingItem>();
    }

    /// <summary>
    /// Cấu trúc AnswerKeyJson và StudentAnswerJson cho câu Sắp xếp thứ tự: danh sách mã bước theo thứ tự.
    /// </summary>
    public class OrderingAnswerPayload
    {
        [JsonProperty("order")]
        public List<string> Order { get; set; } = new List<string>();
    }
}