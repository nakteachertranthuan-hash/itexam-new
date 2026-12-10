using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Entities
{
    /// <summary>
    /// Thực thể Bài học lý thuyết (nội dung HTML do giáo viên thiết kế theo Khối).
    /// </summary>
    public class Lesson
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public string Summary { get; set; }
        public string ContentHtml { get; set; }
        public int OrderIndex { get; set; }
        public bool IsPublished { get; set; } = true;
        public bool IsLocked { get; set; }
        public int CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? UpdatedAt { get; set; }

        // Navigation properties
        public virtual AppUser CreatedByUser { get; set; }
        public virtual ICollection<StudentLesson> StudentLessons { get; set; } = new HashSet<StudentLesson>();
        /// <summary>
        /// Trường sở hữu bài giảng; null nếu chưa xác định trường.
        /// </summary>
        public int? SchoolId { get; set; }

        /// <summary>
        /// Môn học của học liệu (Mặc định 1 = Tin học).
        /// </summary>
        public int SubjectId { get; set; } = 1;

        // Bổ sung vào phần Navigation properties của cả 4 lớp:
        public virtual School School { get; set; }
        public virtual Subject Subject { get; set; }

        /// <summary>
        /// Bài thực hành gắn kèm sau phần lý thuyết (tùy chọn).
        /// </summary>
        public int? PracticeTopicId { get; set; }
        public virtual PracticeTopic PracticeTopic { get; set; }

        /// <summary>
        /// Danh sách câu hỏi kiểm tra cuối bài (JSON, hỗ trợ {Q1} 1 lựa chọn và {Q2} nhiều lựa chọn).
        /// </summary>
        public string QuizQuestionsJson { get; set; }

        /// <summary>
        /// Ngưỡng điểm đạt (thang 10) của bài kiểm tra cuối bài; dưới ngưỡng hệ thống gợi ý ôn lại.
        /// </summary>
        public decimal QuizPassScore { get; set; } = 6.5m;

        public virtual ICollection<StudentLessonQuizAttempt> QuizAttempts { get; set; } = new HashSet<StudentLessonQuizAttempt>();
        public virtual ICollection<StudentLessonNote> StudentNotes { get; set; } = new HashSet<StudentLessonNote>();
    }

    /// <summary>
    /// Kết quả một lượt làm bài kiểm tra cuối bài học (Q1/Q2) của học sinh.
    /// </summary>
    public class StudentLessonQuizAttempt
    {
        public int Id { get; set; }
        public int LessonId { get; set; }
        public int StudentId { get; set; }
        public int AttemptNumber { get; set; } = 1;
        public string AnswersJson { get; set; }
        public int CorrectCount { get; set; }
        public int TotalQuestions { get; set; }
        public decimal Score { get; set; }
        public bool IsPassed { get; set; }
        public DateTime SubmittedAt { get; set; } = DateTime.Now;

        public virtual Lesson Lesson { get; set; }
        public virtual AppUser Student { get; set; }
    }

    /// <summary>
    /// Thực thể Tiến độ học tập của từng học sinh (Quan hệ N-N giữa Học sinh và Bài học).
    /// </summary>
    public class StudentLesson
    {
        public int Id { get; set; }
        public int LessonId { get; set; }
        public int StudentId { get; set; }
        public LearningStatus Status { get; set; } = LearningStatus.Learning;
        public DateTime StartedAt { get; set; } = DateTime.Now;
        public DateTime LastAccessedAt { get; set; } = DateTime.Now;
        public DateTime? CompletedAt { get; set; }

        // Navigation properties
        public virtual Lesson Lesson { get; set; }
        public virtual AppUser Student { get; set; }
    }

    /// <summary>
    /// Ghi chú cá nhân của học sinh gắn với một bài học (hỗ trợ nhiều ghi chú ngắn có tiêu đề/nội dung để tìm kiếm theo từ khóa).
    /// </summary>
    public class StudentLessonNote
    {
        public int Id { get; set; }
        public int StudentId { get; set; }
        public int LessonId { get; set; }

        public string Title { get; set; }
        public string Content { get; set; }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

        public virtual AppUser Student { get; set; }
        public virtual Lesson Lesson { get; set; }
    }
}