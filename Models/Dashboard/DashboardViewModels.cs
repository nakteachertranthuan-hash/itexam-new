using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Dashboard
{
    /// <summary>
    /// Dữ liệu tóm tắt lượt thi gần đây hiển thị trên Dashboard.
    /// </summary>
    public class RecentExamAttemptItem
    {
        public int AttemptId { get; set; }
        public int ExamId { get; set; }
        public string ExamTitle { get; set; }
        public string StudentName { get; set; }
        public string ClassName { get; set; }
        public decimal? TotalScore { get; set; }
        public ExamAttemptStatus Status { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? SubmitTime { get; set; }
    }

    public class StudentExamHistoryViewModel
    {
        public List<RecentExamAttemptItem> Attempts { get; set; }
        public int Page { get; set; }
        public bool HasNextPage { get; set; }
    }

    /// <summary>
    /// Dữ liệu tóm tắt bài thực hành Google Docs/Sheets hiển thị trên Dashboard.
    /// </summary>
    public class RecentPracticeItem
    {
        public int PracticeId { get; set; }
        public int? TopicId { get; set; }
        public string PracticeTitle { get; set; }
        public string StudentName { get; set; }
        public WorkspaceAppType AppType { get; set; }
        public WorkspaceAccessMode AccessMode { get; set; }
        public PracticeStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? EditExpiresAt { get; set; }
        public decimal? Score { get; set; }
        public string TeacherFeedback { get; set; }
    }

    /// <summary>
    /// ViewModel Bảng điều khiển dành cho Học sinh (StudentPortal).
    /// </summary>
    public class StudentDashboardViewModel
    {
        public string FullName { get; set; }
        public string Username { get; set; }
        public string Email { get; set; }
        public string SchoolName { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }

        public bool IsGoogleLinked { get; set; }
        public bool HasLocalPassword { get; set; }

        // Thống kê theo Khối của học sinh
        public int TotalLessonsInGrade { get; set; }
        public int CompletedLessonsCount { get; set; }
        public int TotalPracticeTopicsInGrade { get; set; }
        public int SubmittedPracticesCount { get; set; }
        public int TotalExamsInGrade { get; set; }
        public int CompletedExamsCount { get; set; }
        public decimal? AverageExamScore { get; set; }

        // Nhắc nhở bài kiểm tra đang làm dở (nếu có)
        public int? ActiveExamId { get; set; }
        public string ActiveExamTitle { get; set; }
        public DateTime? ActiveExamExpiresAt { get; set; }
        public bool HasUnresolvedOpenExam { get; set; }

        public List<RecentExamAttemptItem> RecentAttempts { get; set; } = new List<RecentExamAttemptItem>();
        public List<RecentPracticeItem> RecentPractices { get; set; } = new List<RecentPracticeItem>();
    }

    /// <summary>
    /// ViewModel Bảng điều khiển dành cho Giáo viên (TeacherDashboard).
    /// </summary>
    public class TeacherDashboardViewModel
    {
        public string TeacherName { get; set; }
        public string SchoolName { get; set; }
        public bool IsGoogleLinked => LinkedGoogleEmail != null;
        public string LinkedGoogleEmail { get; set; }
        public bool ShowFirstLoginGoogleLinkPrompt { get; set; }

        public int TotalLessons { get; set; }
        public int TotalPracticeTopics { get; set; }
        public int TotalQuestionsInBank { get; set; }
        public int TotalPublishedExams { get; set; }
        public int OpenEditablePracticesCount { get; set; }

        // Danh sách phục vụ các Dropdown bộ lọc trên giao diện
        public List<DashboardClassOption> Classes { get; set; } = new List<DashboardClassOption>();
        public List<DashboardClassOption> StudentAccountClasses { get; set; } = new List<DashboardClassOption>();
        public List<DashboardExamOption> Exams { get; set; } = new List<DashboardExamOption>();
        public List<DashboardPracticeTopicOption> PracticeTopics { get; set; } = new List<DashboardPracticeTopicOption>();

        public List<RecentExamAttemptItem> RecentStudentAttempts { get; set; } = new List<RecentExamAttemptItem>();
        public List<RecentPracticeItem> RecentStudentPractices { get; set; } = new List<RecentPracticeItem>();
        public List<string> AvailableSchoolYears { get; set; } = new List<string>();
    }

    /// <summary>
    /// ViewModel Bảng điều khiển dành cho Quản trị viên (AdminDashboard).
    /// </summary>
    public class AdminDashboardViewModel
    {
        public string SchoolName { get; set; }
        public int TotalSchools { get; set; }
        public int TotalClasses { get; set; }
        public int TotalTeachers { get; set; }
        public int TotalStudents { get; set; }
        public int TotalQuestions { get; set; }
        public int TotalExams { get; set; }
        public int TotalLessons { get; set; }
        public int TotalExamSubmissions { get; set; }
        public int TotalPracticeSubmissions { get; set; }
    }
    /// <summary>
    /// Mục chọn Lớp học hiển thị trên Dropdown bộ lọc của Giáo viên.
    /// </summary>
    public class DashboardClassOption
    {
        public int Id { get; set; }
        public IEnumerable<int> SubjectIds { get; set; } = Array.Empty<int>();
        public IEnumerable<int> PracticeSubjectIds { get; set; } = Array.Empty<int>();
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public bool IsActive { get; set; } = true;
        public string SchoolName { get; set; }
        public int StudentCount { get; set; }
    }

    /// <summary>
    /// Mục chọn Đề kiểm tra hiển thị trên Dropdown bộ lọc của Giáo viên.
    /// </summary>
    public class DashboardExamOption
    {
        public int Id { get; set; }
        public int SubjectId { get; set; }
        public string Title { get; set; }
        public GradeLevel Grade { get; set; }
    }

    /// <summary>
    /// Mục chọn Chủ đề thực hành hiển thị trên Dropdown bộ lọc của Giáo viên.
    /// </summary>
    public class DashboardPracticeTopicOption
    {
        public int Id { get; set; }
        public int SubjectId { get; set; }
        public string Title { get; set; }
        public GradeLevel Grade { get; set; }
    }

    /// <summary>
    /// Dữ liệu từng học sinh trong lớp đối với một đề kiểm tra cụ thể (Chưa làm / Đang làm / Đã nộp).
    /// </summary>
    public class ClassExamStudentStatusItem
    {
        public int StudentId { get; set; }
        public string StudentName { get; set; }
        public string Username { get; set; }
        public string ClassName { get; set; }

        /// <summary>
        /// Trạng thái làm bài: "NotStarted" (Chưa làm), "Doing" (Đang làm), "Completed" (Đã nộp).
        /// </summary>
        public string StatusCode { get; set; }

        public int? AttemptId { get; set; }
        public int? AttemptNumber { get; set; }
        public decimal? TotalScore { get; set; }
        public bool HasPracticeQuestions { get; set; }
        public bool HasPendingPracticeGrade { get; set; }
        public int PendingPracticeCount { get; set; }
        public bool CanVoidAttempt { get; set; }
        public List<int> VoidedAttemptIds { get; set; } = new List<int>();
        public bool IsCurrentlyRetaking { get; set; }
        public bool FocusMonitoringEnabled { get; set; }
        public int TabSwitchCount { get; set; }
        public int DevToolsCount { get; set; }
        public long TotalAwaySeconds { get; set; }
        public string SubmitTimeText { get; set; }

        /// <summary>
        /// Các câu thực hành Docs/Sheets/Slides của lượt đã nộp, theo thứ tự câu trong bài làm; Available khi tệp gốc đã khóa đúng giờ hoặc có bản chụp PDF lịch sử.
        /// </summary>
        public List<ExamPdfLinkItem> PdfLinks { get; set; } = new List<ExamPdfLinkItem>();
    }

    public class ExamPdfLinkItem
    {
        public int QuestionId { get; set; }
        public int DisplayOrder { get; set; }
        public bool Available { get; set; }
        public bool HasOriginalDrive { get; set; }
        public bool HasPdfSnapshot { get; set; }
    }

    public class PracticeCollectionResult
    {
        public int CollectedCount { get; internal set; }
        public int SkippedCount { get; internal set; }
        public int NeedsRetryCount => FailedPractices.Count;
        public List<PracticeCollectionFailure> FailedPractices { get; } = new List<PracticeCollectionFailure>();
    }

    public class PracticeCollectionFailure
    {
        public int PracticeId { get; set; }
        public string StudentName { get; set; }
        public bool SaveFailed { get; set; }
    }

    /// <summary>
    /// Dữ liệu từng học sinh trong lớp đối với một chủ đề thực hành cụ thể.
    /// </summary>
    public class TeacherPracticeFilterItem
    {
        public int StudentId { get; set; }
        public string StudentName { get; set; }
        public string Username { get; set; }
        public string ClassName { get; set; }

        public int? PracticeId { get; set; }
        public int TopicId { get; set; }
        public string PracticeTitle { get; set; }

        /// <summary>
        /// Trạng thái: NotStarted, Open, Locked, Submitted, Reviewed hoặc Graded.
        /// </summary>
        public string StatusCode { get; set; }

        public WorkspaceAppType AppType { get; set; }
        public WorkspaceAccessMode AccessMode { get; set; }
        public PracticeStatus? Status { get; set; }
        public string StartedTimeText { get; set; }
        public string ClosedTimeText { get; set; }
        public decimal? Score { get; set; }
        public string TeacherFeedback { get; set; }
    }
}