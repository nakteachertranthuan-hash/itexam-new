using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Web.Mvc;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Teacher
{
    /// <summary>
    /// Điều kiện lọc danh sách câu hỏi trên SQL Server.
    /// </summary>
    public class QuestionFilterInputModel
    {
        public int? ExamSchoolId { get; set; }
        public int? SubjectId { get; set; }
        public int Page { get; set; } = 1;
        public GradeLevel? Grade { get; set; }
        public QuestionType? QuestionType { get; set; }
        public QuestionDifficulty? Difficulty { get; set; }
        public string Keyword { get; set; }
    }

    public class QuestionBankPageViewModel
    {
        public List<QuestionBankListItemViewModel> Items { get; set; }
        public int Page { get; set; }
        public int TotalPages { get; set; }
        public int TotalCount { get; set; }
    }

    /// <summary>
    /// Dữ liệu hiển thị một câu hỏi trong danh sách Ngân hàng câu hỏi của Giáo viên.
    /// </summary>
    public class QuestionBankListItemViewModel
    {
        public int Id { get; set; }
        public int SubjectId { get; set; }
        public GradeLevel Grade { get; set; }
        public QuestionType QuestionType { get; set; }
        public string QuestionTypeName { get; set; }
        public QuestionDifficulty Difficulty { get; set; }
        public string ContentHtml { get; set; }
        public string Summary { get; set; }
        public int UsageCount { get; set; }
    }

    /// <summary>
    /// ViewModel thêm mới hoặc cập nhật một câu hỏi đa hình vào Ngân hàng câu hỏi.
    /// </summary>
    public class QuestionUpsertViewModel
    {
        public int? Id { get; set; }
        public int? SchoolId { get; set; }
        public int? SubjectId { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Khối lớp.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Loại câu hỏi.")]
        public QuestionType QuestionType { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Mức độ câu hỏi.")]
        public QuestionDifficulty Difficulty { get; set; } = QuestionDifficulty.Medium;

        [Required(ErrorMessage = "Vui lòng chọn Quy tắc tính điểm.")]
        public QuestionScoringRule ScoringRule { get; set; } = QuestionScoringRule.AllOrNothing;

        [AllowHtml]
        [Required(ErrorMessage = "Nội dung câu dẫn không được để trống.")]
        public string ContentHtml { get; set; }

        [Required(ErrorMessage = "Thiếu cấu trúc phương án lựa chọn (OptionsJson).")]
        [AllowHtml] // Literal code in JSON text is not executable HTML; service validates and escapes it.
        public string OptionsJson { get; set; }
        public string TemplateFileName { get; set; }
        public string TemplateRevision { get; set; }

        [Required(ErrorMessage = "Thiếu dữ liệu đáp án đúng (AnswerKeyJson).")]
        [AllowHtml] // Literal code in JSON text is not executable HTML; service validates and escapes it.
        public string AnswerKeyJson { get; set; }

        [AllowHtml]
        public string ExplanationHtml { get; set; }
    }

    /// <summary>
    /// Thông tin một câu hỏi được Giáo viên chọn đưa vào Đề kiểm tra kèm điểm số riêng.
    /// </summary>
    [ModelBinder(typeof(ExamQuestionPickItemBinder))]
    public class ExamQuestionPickItem
    {
        internal const string InvalidScoreMessage = "Điểm mỗi câu phải từ 0,001 đến 10 và có tối đa 3 chữ số thập phân.";

        [Required]
        public int QuestionId { get; set; }

        [Range(0.001, 10.0, ErrorMessage = InvalidScoreMessage)]
        public decimal Score { get; set; }

        public int OrderIndex { get; set; }

        internal static bool IsValidScore(decimal score)
        {
            return score > 0m && score <= 10m && decimal.Round(score, 3) == score;
        }
    }

    internal sealed class ExamQuestionPickItemBinder : DefaultModelBinder
    {
        protected override object GetPropertyValue(ControllerContext controllerContext, ModelBindingContext bindingContext,
            PropertyDescriptor propertyDescriptor, IModelBinder propertyBinder)
        {
            if (propertyDescriptor.Name != nameof(ExamQuestionPickItem.Score))
                return base.GetPropertyValue(controllerContext, bindingContext, propertyDescriptor, propertyBinder);

            var value = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);
            if (value != null)
            {
                bindingContext.ModelState.SetModelValue(bindingContext.ModelName, value);
                // Form values are arrays; MVC's JSON provider exposes numbers as CLR values.
                var raw = value.RawValue is string[] formValues
                    ? (formValues.Length == 1 ? formValues[0] : null)
                    : Convert.ToString(value.RawValue, CultureInfo.InvariantCulture);

                raw = raw?.Trim();
                if (raw != null && Regex.IsMatch(raw, @"\A(?:[0-9]+(?:[.,][0-9]{1,3})?|[.,][0-9]{1,3})\z") &&
                    decimal.TryParse(raw.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var score) &&
                    ExamQuestionPickItem.IsValidScore(score))
                {
                    return score;
                }
            }

            bindingContext.ModelState.AddModelError(bindingContext.ModelName, ExamQuestionPickItem.InvalidScoreMessage);
            return 0m;
        }
    }

    /// <summary>
    /// ViewModel tạo mới hoặc cập nhật Đề kiểm tra từ các câu hỏi trong ngân hàng.
    /// </summary>
    public class ExamUpsertViewModel
    {
        public int? Id { get; set; }
        public int? SchoolId { get; set; }
        public int? SubjectId { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Khối lớp cho đề kiểm tra.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên đề kiểm tra.")]
        [StringLength(300, ErrorMessage = "Tên đề kiểm tra không vượt quá 300 ký tự.")]
        public string Title { get; set; }

        [StringLength(1000, ErrorMessage = "Mô tả không vượt quá 1000 ký tự.")]
        public string Description { get; set; }

        [StringLength(50, ErrorMessage = "Mã kỳ kiểm tra không vượt quá 50 ký tự.")]
        public string AccessCode { get; set; }
        public string QuestionMatrixJson { get; set; }

        [Range(5, 180, ErrorMessage = "Thời gian làm bài phải từ 5 đến 180 phút.")]
        public int DurationMinutes { get; set; } = 45;

        [Range(1, 20, ErrorMessage = "Số lượt làm bài tối đa phải từ 1 đến 20.")]
        public int MaxAttempts { get; set; } = 1;

        public bool ShuffleQuestions { get; set; } = true;
        public bool ShuffleOptions { get; set; } = true;
        public bool EnableFocusMonitoring { get; set; }
        public bool AllowStudentViewResult { get; set; }
        public bool IsPublished { get; set; } = true;

        [Required(ErrorMessage = "Đề kiểm tra phải có ít nhất một câu hỏi.")]
        public List<ExamQuestionPickItem> SelectedQuestions { get; set; } = new List<ExamQuestionPickItem>();
    }

    /// <summary>
    /// Điều kiện lọc danh sách các kỳ kiểm tra của Giáo viên.
    /// </summary>
    public class ExamFilterInputModel
    {
        public GradeLevel? Grade { get; set; }
        public bool? IsPublished { get; set; }
        public string Keyword { get; set; }
    }

    [System.Serializable]
    public class ExamSchoolMappingRow
    {
        public int Line { get; set; }
        public int ExamId { get; set; }
        public int SchoolId { get; set; }
        public string EvidenceNote { get; set; }
        public bool ExamIsSchoolless { get; set; }
        public bool SchoolExists { get; set; }
        public int? CreatorSchoolId { get; set; }
        public List<int> AttemptSchoolIds { get; set; } = new List<int>();
        public int UnknownSchoolAttempts { get; set; }
        public int OpenAttempts { get; set; }
        public List<int> IncompatibleQuestionIds { get; set; } = new List<int>();
        public string Status { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Thông tin hiển thị một kỳ kiểm tra trong bảng Quản lý Kỳ kiểm tra.
    /// </summary>
    public class ExamManageListItemViewModel
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string AccessCode { get; set; }
        public string QuestionMatrixJson { get; set; }
        public int DurationMinutes { get; set; }
        public int MaxAttempts { get; set; }
        public bool IsPublished { get; set; }
        public int QuestionCount { get; set; }
        public int EffectiveQuestionCount { get; set; }
        public decimal TotalScore { get; set; }
        public int AttemptCount { get; set; }
        public string CreatedAtText { get; set; }
    }

    /// <summary>
    /// Dữ liệu đầy đủ của một kỳ kiểm tra kèm danh sách câu hỏi đã gắn (phục vụ nạp lên form Sửa đề thi).
    /// </summary>
    public class ExamDetailForEditViewModel
    {
        public int Id { get; set; }
        public int? SchoolId { get; set; }
        public int SubjectId { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public string AccessCode { get; set; }
        public string QuestionMatrixJson { get; set; }
        public int DurationMinutes { get; set; }
        public int MaxAttempts { get; set; }
        public bool ShuffleQuestions { get; set; }
        public bool ShuffleOptions { get; set; }
        public bool EnableFocusMonitoring { get; set; }
        public bool AllowStudentViewResult { get; set; }
        public bool IsPublished { get; set; }

        public List<ExamQuestionDetailPickItem> Questions { get; set; } = new List<ExamQuestionDetailPickItem>();
    }

    public class ExamQuestionDetailPickItem
    {
        public int QuestionId { get; set; }
        public GradeLevel Grade { get; set; }
        public QuestionType QuestionType { get; set; }
        public string QuestionTypeName { get; set; }
        public string ContentHtml { get; set; }
        public decimal Score { get; set; }
        public int OrderIndex { get; set; }
    }
}