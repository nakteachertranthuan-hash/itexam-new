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
        public int CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? UpdatedAt { get; set; }

        // Navigation properties
        public virtual AppUser CreatedByUser { get; set; }
        public virtual ICollection<StudentLesson> StudentLessons { get; set; } = new HashSet<StudentLesson>();
        /// <summary>
        /// Phạm vi Trường học sở hữu học liệu (Null = học liệu mẫu dùng chung toàn hệ thống).
        /// </summary>
        public int? SchoolId { get; set; }

        /// <summary>
        /// Môn học của học liệu (Mặc định 1 = Tin học).
        /// </summary>
        public int SubjectId { get; set; } = 1;

        // Bổ sung vào phần Navigation properties của cả 4 lớp:
        public virtual School School { get; set; }
        public virtual Subject Subject { get; set; }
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
}