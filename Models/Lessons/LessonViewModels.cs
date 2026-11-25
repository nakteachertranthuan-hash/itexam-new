using System;
using System.ComponentModel.DataAnnotations;
using System.Web.Mvc;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Lessons
{
    /// <summary>
    /// Thông tin tóm tắt bài học hiển thị trên danh sách của Học sinh kèm trạng thái tiến độ.
    /// </summary>
    public class LessonCatalogItemViewModel
    {
        public int LessonId { get; set; }
        public GradeLevel Grade { get; set; }
        public int OrderIndex { get; set; }
        public string Title { get; set; }
        public string Summary { get; set; }
        public LearningStatus Status { get; set; }
        public DateTime? LastAccessedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
    }

    /// <summary>
    /// Chi tiết nội dung bài học HTML và điều hướng bài học liền kề.
    /// </summary>
    public class LessonDetailViewModel
    {
        public int LessonId { get; set; }
        public GradeLevel Grade { get; set; }
        public int OrderIndex { get; set; }
        public string Title { get; set; }
        public string Summary { get; set; }
        public string ContentHtml { get; set; }
        public LearningStatus Status { get; set; }
        public DateTime? CompletedAt { get; set; }

        public int? PreviousLessonId { get; set; }
        public int? NextLessonId { get; set; }
    }

    /// <summary>
    /// ViewModel dành riêng cho Giáo viên và Admin khi tạo mới hoặc cập nhật bài giảng HTML.
    /// </summary>
    public class LessonUpsertViewModel
    {
        public int? Id { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Khối lớp cho bài học.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tiêu đề bài học.")]
        [StringLength(300, ErrorMessage = "Tiêu đề không vượt quá 300 ký tự.")]
        public string Title { get; set; }

        [StringLength(1000, ErrorMessage = "Tóm tắt không vượt quá 1000 ký tự.")]
        public string Summary { get; set; }

        /// <summary>
        /// Cho phép nhận mã HTML từ trình soạn thảo (CKEditor / TinyMCE) của Giáo viên.
        /// </summary>
        [AllowHtml]
        [Required(ErrorMessage = "Nội dung bài học không được để trống.")]
        public string ContentHtml { get; set; }

        [Range(1, 500, ErrorMessage = "Thứ tự bài học phải từ 1 đến 500.")]
        public int OrderIndex { get; set; } = 1;

        public bool IsPublished { get; set; } = true;
    }
}