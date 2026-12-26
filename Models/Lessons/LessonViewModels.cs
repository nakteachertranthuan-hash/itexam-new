using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;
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
        public bool IsLocked { get; set; }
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
        public bool QuizUnavailable { get; set; }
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
        public LessonContentType ContentType { get; set; }
        public int? InteractiveVersion { get; set; }
        public InteractiveLessonViewerViewModel InteractiveViewer { get; set; }
        public VideoLessonViewerViewModel VideoViewer { get; set; }
        public LearningStatus Status { get; set; }
        public DateTime? CompletedAt { get; set; }

        public int? PreviousLessonId { get; set; }
        public int? NextLessonId { get; set; }

        // Chặng 2: Thực hành gắn kèm (nếu có)
        public int? PracticeTopicId { get; set; }
        public string PracticeTopicTitle { get; set; }
        public string PracticeInstructionsHtml { get; set; }
        public bool HasPracticeInstructionFile { get; set; }
        public WorkspaceAppType? PracticeAppType { get; set; }
        public int? StudentPracticeId { get; set; }
        public bool StudentPracticeIsLocked { get; set; }
        public PracticeStatus? StudentPracticeStatus { get; set; }
        public decimal? StudentPracticeScore { get; set; }

        // Chặng 3: Kiểm tra cuối bài ({Q1} / {Q2})
        public bool QuizUnavailable { get; set; }
        public decimal QuizPassScore { get; set; } = 6.5m;
        public string QuizVersionToken { get; set; }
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
        public int? SubjectId { get; set; }
        public LessonContentType ContentType { get; set; }
        public int? InteractiveVersion { get; set; }

        [AllowHtml]
        public string InteractiveCheckpointsJson { get; set; }
        public string YouTubeUrl { get; set; }
        [AllowHtml]
        public string VideoQuestionsJson { get; set; }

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
        public string ContentHtml { get; set; }

        [Range(1, 500, ErrorMessage = "Thứ tự bài học phải từ 1 đến 500.")]
        public int OrderIndex { get; set; } = 1;

        public bool? IsPublished { get; set; }
        public bool IsLocked { get; set; }

        /// <summary>
        /// Bài thực hành gắn kèm (tùy chọn).
        /// </summary>
        public int? PracticeTopicId { get; set; }

        /// <summary>
        /// JSON danh sách câu hỏi kiểm tra Q1/Q2 soạn ngay trong bài học.
        /// </summary>
        [AllowHtml]
        public string QuizQuestionsJson { get; set; }

        [Range(typeof(decimal), "1", "10", ErrorMessage = "Ngưỡng điểm đạt phải từ 1 đến 10.")]
        public decimal QuizPassScore { get; set; } = 6.5m;
    }

    public class InteractiveLessonViewerViewModel
    {
        public int LessonId { get; set; }
        public string Title { get; set; }
        public int Version { get; set; }
        public string FrameToken { get; set; }
        public LessonContentType ContentType { get; set; }
        public IReadOnlyList<InteractiveCheckpointState> Checkpoints { get; set; }
    }

    public class InteractiveCheckpointState
    {
        public string Key { get; set; }
        public string Prompt { get; set; }
        public bool Verified { get; set; }
    }

    public class VideoLessonViewerViewModel
    {
        public int LessonId { get; set; }
        public int Version { get; set; }
        public string YouTubeVideoId { get; set; }
        public bool IsStudent { get; set; }
        public IReadOnlyList<VideoQuestionViewModel> Questions { get; set; }
    }

    public class VideoQuestionViewModel : InteractiveCheckpointState
    {
        public int TimeSeconds { get; set; }
        public string[] Options { get; set; }
    }

    public class VideoEndedRequest
    {
        public int? LessonId { get; set; }
        public int Version { get; set; }
    }

    public class CheckpointStudentProgress
    {
        public string Name { get; set; }
        public string ClassName { get; set; }
        public int VerifiedCount { get; set; }
        public bool Completed { get; set; }
    }

    public class SubmitCheckpointRequest
    {
        public int? LessonId { get; set; }
        public int Version { get; set; }
        public string CheckpointId { get; set; }
        [AllowHtml]
        public string AnswerJson { get; set; }
    }

    public class SubmitCheckpointResult
    {
        public bool Verified { get; set; }
        public bool Completed { get; set; }
        public int VerifiedCount { get; set; }
    }

    public class LessonPracticeOptionViewModel
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public WorkspaceAppType AppType { get; set; }
    }

    /// <summary>
    /// Một thẻ ghi chú ngắn có tiêu đề và nội dung của học sinh gắn với một bài học.
    /// </summary>
    public class StudentLessonNoteItemViewModel
    {
        public int Id { get; set; }
        public int LessonId { get; set; }
        public int LessonOrderIndex { get; set; }
        public string LessonTitle { get; set; }
        public string Title { get; set; }
        public string Content { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        // Canonical explicit instant for new UI. Retain original UTC DateTime properties
        // for existing MVC JSON consumers (now correctly tagged at the note mapper).
        public string CreatedAtIsoUtc { get; set; }
        public string UpdatedAtIsoUtc { get; set; }
    }

    public class StudentLessonNoteListViewModel
    {
        public string Query { get; set; }
        public int? LessonId { get; set; }
        public int TotalCount { get; set; }
        public List<StudentLessonNoteItemViewModel> Items { get; set; } = new List<StudentLessonNoteItemViewModel>();
    }

    public class SaveStudentLessonNoteInputModel
    {
        public int? Id { get; set; }

        [Range(1, int.MaxValue)]
        public int LessonId { get; set; }

        [AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập tiêu đề ngắn cho ghi chú.")]
        [StringLength(200, MinimumLength = 1, ErrorMessage = "Tiêu đề ghi chú không vượt quá 200 ký tự.")]
        public string Title { get; set; }

        [AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập nội dung ghi chú.")]
        [StringLength(2000, MinimumLength = 1, ErrorMessage = "Nội dung ghi chú không vượt quá 2000 ký tự.")]
        public string Content { get; set; }
    }
}