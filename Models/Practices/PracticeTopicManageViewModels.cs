using System.ComponentModel.DataAnnotations;
using System.Web.Mvc;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Practices
{
    /// <summary>
    /// ViewModel tạo mới hoặc cập nhật Chủ đề thực hành (Google Docs / Google Sheets).
    /// </summary>
    public class PracticeTopicUpsertViewModel
    {
        public int? SchoolId { get; set; }

        public int? Id { get; set; }
        
        [Required(ErrorMessage = "Vui lòng chọn Khối lớp.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn ứng dụng thực hành (Google Docs hoặc Google Sheets).")]
        public WorkspaceAppType AppType { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên bài thực hành.")]
        [StringLength(300, ErrorMessage = "Tên bài thực hành không được vượt quá 300 ký tự.")]
        public string Title { get; set; }

        [Range(5, 180, ErrorMessage = "Thời lượng thực hành phải từ 5 đến 180 phút.")]
        public int DefaultDurationMinutes { get; set; } = 45;

        [AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập nội dung hướng dẫn thực hành cho học sinh.")]
        public string InstructionsHtml { get; set; }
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
}