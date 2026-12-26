using System;
using System.ComponentModel.DataAnnotations;
using System.Web.Mvc;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Practices
{
    // Read-only status for the owner's practice list. A retry nonce is disclosed only
    // to the same authenticated actor and current exact open generation.
    public sealed class PracticeClosureStatusViewModel
    {
        public int PracticeId { get; set; }
        public Guid? RequestId { get; set; }
        public Guid? OpenGeneration { get; set; }
        public bool RequestedSubmit { get; set; }
        public bool IsHold { get; set; }
    }

    /// <summary>
    /// ViewModel tạo mới hoặc cập nhật Chủ đề thực hành (Google Docs, Sheets, Slides hoặc draw.io).
    /// </summary>
    public class PracticeTopicUpsertViewModel
    {
        public int? SchoolId { get; set; }
        public int? SubjectId { get; set; }

        public int? Id { get; set; }
        
        [Required(ErrorMessage = "Vui lòng chọn Khối lớp.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn ứng dụng thực hành (Google Docs, Sheets, Slides hoặc draw.io).")]
        public WorkspaceAppType AppType { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên bài thực hành.")]
        [StringLength(300, ErrorMessage = "Tên bài thực hành không được vượt quá 300 ký tự.")]
        public string Title { get; set; }

        [Range(5, 180, ErrorMessage = "Thời lượng thực hành phải từ 5 đến 180 phút.")]
        public int DefaultDurationMinutes { get; set; } = 45;

        [AllowHtml]
        public string InstructionsHtml { get; set; }
        public string InstructionFileName { get; set; }
        public string TemplateFileName { get; set; }
        public bool RemoveTemplate { get; set; }
    }

    /// <summary>
    /// Điều kiện lọc danh sách chủ đề thực hành.
    /// </summary>
    public class PracticeTopicFilterInputModel
    {
        public GradeLevel? Grade { get; set; }
        public WorkspaceAppType? AppType { get; set; }
        public string Keyword { get; set; }
    }

    /// <summary>
    /// Thông tin hiển thị một chủ đề thực hành trong bảng quản lý của Giáo viên.
    /// </summary>
    public class PracticeTopicListItemViewModel
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public WorkspaceAppType AppType { get; set; }
        public string AppTypeName { get; set; }
        public string Title { get; set; }
        public int DefaultDurationMinutes { get; set; }
        public int SubmissionCount { get; set; }
        public string CreatedAtText { get; set; }
    }

    /// <summary>
    /// Nhãn, biểu tượng và màu hiển thị của từng ứng dụng thực hành.
    /// </summary>
    public static class PracticeAppDisplay
    {
        public static string Name(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleSheets: return "Google Sheets";
                case WorkspaceAppType.GoogleSlides: return "Google Slides";
                case WorkspaceAppType.DrawIO: return "draw.io";
                default: return "Google Docs";
            }
        }

        public static string Icon(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleSheets: return "mdi:file-table-box-outline";
                case WorkspaceAppType.GoogleSlides: return "mdi:file-presentation-box";
                case WorkspaceAppType.DrawIO: return "mdi:sitemap-outline";
                default: return "mdi:file-document-edit-outline";
            }
        }

        public static string BadgeClass(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleSheets: return "bg-success";
                case WorkspaceAppType.GoogleSlides: return "bg-warning text-dark";
                case WorkspaceAppType.DrawIO: return "bg-info text-dark";
                default: return "bg-primary";
            }
        }
    }
}
