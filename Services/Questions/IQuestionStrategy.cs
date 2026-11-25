using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.QuestionPayloads;

namespace itexam_v2.Services.Questions
{
    /// <summary>
    /// Giao diện đa hình chuẩn hóa hành vi cho mọi loại câu hỏi trong hệ thống.
    /// Khi bổ sung loại câu hỏi mới, chỉ cần tạo class mới thực thi interface này.
    /// </summary>
    public interface IQuestionStrategy
    {
        /// <summary>
        /// Loại câu hỏi mà chiến lược này đảm nhận.
        /// </summary>
        QuestionType SupportedType { get; }

        /// <summary>
        /// Kiểm tra tính hợp lệ của dữ liệu JSON khi Giáo viên tạo hoặc cập nhật câu hỏi.
        /// </summary>
        model_Result<bool> ValidatePayload(string optionsJson, string answerKeyJson);

        /// <summary>
        /// Xử lý chuỗi OptionsJson trước khi gửi xuống giao diện Học sinh làm bài (hỗ trợ trộn phương án).
        /// </summary>
        string BuildClientOptionsJson(string optionsJson, bool shuffleOptions);

        /// <summary>
        /// Chấm điểm câu trả lời của học sinh dựa trên đáp án gốc và quy tắc tính điểm.
        /// </summary>
        model_Result<QuestionGradeResult> Grade(
            string answerKeyJson,
            string studentAnswerJson,
            decimal maxScore,
            QuestionScoringRule scoringRule);
    }
}