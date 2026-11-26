using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Services.Lessons;

namespace itexam_v2.Models.Lessons
{
    /// <summary>
    /// Thông tin tóm tắt bài học hiển thị trên lộ trình học của Học sinh (Lý thuyết → Thực hành → Kiểm tra).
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

        // Chặng 2: Thực hành (nếu có)
        public int? PracticeTopicId { get; set; }
        public string PracticeTopicTitle { get; set; }
        public WorkspaceAppType? PracticeAppType { get; set; }
        public PracticeStatus? StudentPracticeStatus { get; set; }
        public decimal? StudentPracticeScore { get; set; }

        // Chặng 3: Kiểm tra cuối bài ({Q1} / {Q2})
        public int QuizQuestionCount { get; set; }
        public decimal QuizPassScore { get; set; } = 6.5m;
        public int QuizAttemptsCount { get; set; }
        public decimal? BestQuizScore { get; set; }
        public bool QuizPassed { get; set; }

        // Gợi ý ôn tập nội dung còn yếu
        public bool NeedsReview { get; set; }
        public string ReviewReason { get; set; }
        public string RecommendedStep { get; set; }
        public string NextStepLabel { get; set; }
    }

    /// <summary>
    /// Chi tiết nội dung bài học 3 chặng (Lý thuyết → Thực hành → Kiểm tra Q1/Q2) và điều hướng bài học liền kề.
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

        // Chặng 2: Thực hành gắn kèm (nếu có)
        public int? PracticeTopicId { get; set; }
        public string PracticeTopicTitle { get; set; }
        public string PracticeInstructionsHtml { get; set; }
        public WorkspaceAppType? PracticeAppType { get; set; }
        public int? StudentPracticeId { get; set; }
        public bool StudentPracticeIsLocked { get; set; }
        public PracticeStatus? StudentPracticeStatus { get; set; }
        public decimal? StudentPracticeScore { get; set; }

        // Chặng 3: Kiểm tra cuối bài ({Q1} / {Q2})
        public decimal QuizPassScore { get; set; } = 6.5m;
        public List<LessonQuizStudentQuestionViewModel> QuizQuestions { get; set; } = new List<LessonQuizStudentQuestionViewModel>();
        public int QuizAttemptsCount { get; set; }
        public decimal? BestQuizScore { get; set; }
        public decimal? LatestQuizScore { get; set; }
        public bool QuizPassed { get; set; }

        // Gợi ý ôn lại nếu còn yếu
        public bool NeedsReview { get; set; }
        public string ReviewReason { get; set; }
        public bool IsStudentView { get; set; }
    }

    /// <summary>
    /// ViewModel dành riêng cho Giáo viên và Admin khi tạo mới hoặc cập nhật bài giảng &amp; lộ trình học.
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

        /// <summary>
        /// Bài thực hành gắn kèm (tùy chọn).
        /// </summary>
        public int? PracticeTopicId { get; set; }

        /// <summary>
        /// JSON danh sách câu hỏi kiểm tra Q1/Q2 soạn ngay trong bài học.
        /// </summary>
        [AllowHtml]
        public string QuizQuestionsJson { get; set; }

        [Range(1, 10, ErrorMessage = "Ngưỡng điểm đạt phải từ 1 đến 10.")]
        public decimal QuizPassScore { get; set; } = 6.5m;
    }

    public class LessonPracticeOptionViewModel
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public WorkspaceAppType AppType { get; set; }
    }
}