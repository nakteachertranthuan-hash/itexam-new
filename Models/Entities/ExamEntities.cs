using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Entities
{
    public class ExamSchoolAssignment
    {
        public long Id { get; set; }
        public Guid BatchId { get; set; }
        public int AppliedByUserId { get; set; }
        public DateTime AppliedAtUtc { get; set; }
        public int ExamId { get; set; }
        public int? OldSchoolId { get; set; }
        public int NewSchoolId { get; set; }
        public string EvidenceNote { get; set; }
    }

    /// <summary>
    /// Thực thể Câu hỏi trong ngân hàng câu hỏi (Lưu trữ đa hình qua JSON).
    /// </summary>
    public class Question
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public QuestionType QuestionType { get; set; }
        public QuestionDifficulty Difficulty { get; set; } = QuestionDifficulty.Medium;
        public QuestionScoringRule ScoringRule { get; set; } = QuestionScoringRule.AllOrNothing;

        public string ContentHtml { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa cấu trúc phương án hiển thị cho học sinh (Không chứa đáp án đúng).
        /// </summary>
        public string OptionsJson { get; set; }
        public string UploadedTemplateName { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa đáp án chuẩn dùng ở phía Server để chấm điểm.
        /// </summary>
        public string AnswerKeyJson { get; set; }

        public string ExplanationHtml { get; set; }
        public bool IsActive { get; set; } = true;

        public int CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? UpdatedAt { get; set; }

        // Navigation properties
        public virtual AppUser CreatedByUser { get; set; }
        public virtual ICollection<ExamQuestion> ExamQuestions { get; set; } = new HashSet<ExamQuestion>();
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
    /// Thực thể Đề kiểm tra theo Khối.
    /// </summary>
    public class Exam
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public int DurationMinutes { get; set; } = 45;
        public int MaxAttempts { get; set; } = 1;

        /// <summary>
        /// Mã kỳ kiểm tra (Mật khẩu vào phòng thi). Để Null hoặc rỗng nếu không yêu cầu mã.
        /// </summary>
        public string AccessCode { get; set; }
        public string QuestionMatrixJson { get; set; }

        public bool ShuffleQuestions { get; set; } = true;
        public bool ShuffleOptions { get; set; } = true;
        public bool EnableFocusMonitoring { get; set; }
        /// <summary>Cho phép học sinh xem điểm, đáp án và lời giải sau khi nộp bài.</summary>
        public bool AllowStudentViewResult { get; set; }
        public bool IsPublished { get; set; } = false;

        public int CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual AppUser CreatedByUser { get; set; }
        public virtual ICollection<ExamQuestion> ExamQuestions { get; set; } = new HashSet<ExamQuestion>();
        public virtual ICollection<ExamAttempt> ExamAttempts { get; set; } = new HashSet<ExamAttempt>();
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
    /// Thực thể Trung gian gắn Câu hỏi vào Đề kiểm tra (1 câu hỏi có thể thuộc nhiều đề thi).
    /// </summary>
    public class ExamQuestion
    {
        public int ExamId { get; set; }
        public int QuestionId { get; set; }

        /// <summary>
        /// Điểm số của câu hỏi này trong đề kiểm tra hiện tại.
        /// </summary>
        public decimal Score { get; set; }
        public int OrderIndex { get; set; }

        // Navigation properties
        public virtual Exam Exam { get; set; }
        public virtual Question Question { get; set; }
    }

    /// <summary>
    /// Thực thể Lượt làm bài kiểm tra của học sinh.
    /// </summary>
    public class ExamAttempt
    {
        public int Id { get; set; }
        public int ExamId { get; set; }
        public int StudentId { get; set; }
        public int? ClassId { get; set; }
        public int AttemptNumber { get; set; } = 1;

        public DateTime StartTime { get; set; } = DateTime.Now;
        public DateTime ExpiresAt { get; set; }
        public DateTime? SubmitTime { get; set; }
        public bool FocusMonitoringEnabled { get; set; }

        public decimal TotalScore { get; set; }
        public DateTime? TeacherGradedAt { get; set; }
        public int? TeacherGradedByUserId { get; set; }
        public string TeacherFeedback { get; set; }
        public DateTime? VoidedAtUtc { get; set; }
        public int? VoidedByUserId { get; set; }
        public string VoidReason { get; set; }
        public ExamAttemptStatus Status { get; set; } = ExamAttemptStatus.Doing;

        // Navigation properties
        public virtual Exam Exam { get; set; }
        public virtual AppUser Student { get; set; }
        public virtual SchoolClass SchoolClass { get; set; }
        public virtual ICollection<ExamAttemptAnswer> Answers { get; set; } = new HashSet<ExamAttemptAnswer>();
        public virtual ICollection<ExamFocusEvent> FocusEvents { get; set; } = new HashSet<ExamFocusEvent>();
    }

    public class ExamFocusEvent
    {
        public const string TabHidden = "TabHidden";
        public const string DevToolsDetected = "DevToolsDetected";

        public int Id { get; set; }
        public int ExamAttemptId { get; set; }
        public string ClientEventId { get; set; }
        public string EventType { get; set; }
        public DateTime OccurredAtUtc { get; set; }
        public int? DurationSeconds { get; set; }
        public string Note { get; set; }

        public virtual ExamAttempt ExamAttempt { get; set; }
    }

    /// <summary>
    /// Thực thể Chi tiết câu trả lời của học sinh trong một lượt thi.
    /// </summary>
    public class ExamAttemptAnswer
    {
        public int Id { get; set; }
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }

        /// <summary>
        /// Chuỗi JSON lưu lựa chọn/câu trả lời thực tế của học sinh.
        /// </summary>
        public string StudentAnswerJson { get; set; }

        // Monotonically increasing version of the answer payload, independent of flags/grading.
        public long AnswerRevision { get; set; }

        public bool IsCorrect { get; set; }
        public bool IsFlagged { get; set; } = false;
        public decimal EarnedScore { get; set; }
        public decimal? MaxScoreAtStart { get; set; }

        /// <summary>
        /// Phiên bản câu hỏi chốt lúc bắt đầu lượt thi: hiển thị, chấm và xem lại đều dùng bản này,
        /// giáo viên sửa câu hỏi giữa giờ không ảnh hưởng lượt đã mở. Null = lượt cũ, dùng câu hiện hành.
        /// </summary>
        public QuestionType? QuestionTypeAtStart { get; set; }
        public QuestionScoringRule? ScoringRuleAtStart { get; set; }
        public string ContentHtmlAtStart { get; set; }
        public string OptionsJsonAtStart { get; set; }
        public string AnswerKeyJsonAtStart { get; set; }
        public string ExplanationHtmlAtStart { get; set; }

        public DateTime UpdatedAt { get; set; } = DateTime.Now;

        /// <summary>
        /// Câu thực hành: điểm do giáo viên chấm tay, tổng điểm lượt thi là tạm tính cho tới khi chấm xong.
        /// </summary>
        public bool RequiresManualGrading { get; set; }
        public DateTime? ManualGradedAt { get; set; }
        public int? ManualGradedByUserId { get; set; }
        public string TeacherFeedback { get; set; }

        // Navigation properties
        public virtual ExamAttempt Attempt { get; set; }
        public virtual Question Question { get; set; }
    }

    /// <summary>
    /// Bài làm thực hành của một học sinh cho một câu trong một lượt thi (tệp Drive riêng hoặc ảnh PNG draw.io).
    /// Content là bản chụp đã thu lúc nộp bài/hết giờ, chỉ người có quyền xem kết quả lượt thi mới tải được.
    /// </summary>
    public class ExamPracticeArtifact
    {
        public int Id { get; set; }
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public int SchoolId { get; set; }
        public int StudentId { get; set; }
        public WorkspaceAppType AppType { get; set; }

        public string CloudFileId { get; set; }
        public string PermissionId { get; set; }
        public string EditUrl { get; set; }
        public DateTime? DriveLockedAt { get; set; }
        public DateTime? DriveVerificationCutoff { get; set; }
        public DateTime? DriveVerifiedAtUtc { get; set; }
        public DateTime? DriveVerifiedModifiedUtc { get; set; }
        public string DriveVerifiedRevisionId { get; set; }
        // Capture and submitted viewer publication are independent. Null means not yet verified.
        public DateTime? SubmittedViewerVerifiedAtUtc { get; set; }
        public string SubmittedViewerError { get; set; }

        public byte[] Content { get; set; }
        public string ContentType { get; set; }
        public DateTime? CapturedAt { get; set; }
        public string CaptureError { get; set; }

        /// <summary>
        /// Phiên bản lưu trữ chốt lúc tạo bài làm; phiên bản 2 lưu ảnh draw.io trên Drive (DrawingFileId) thay vì Content.
        /// </summary>
        public int StorageVersion { get; set; } = PracticeStorageVersions.V1;
        public string DrawingFileId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;

        public virtual ExamAttempt Attempt { get; set; }
        public virtual Question Question { get; set; }
    }

    public class ExamPracticeCaptureJob
    {
        public int ArtifactId { get; set; }
        public bool CaptureRequested { get; set; }
        public int Attempts { get; set; }
        public int PublicationAttempts { get; set; }
        public bool PublicationOnly { get; set; }
        public DateTime? AvailableAtUtc { get; set; }
        public DateTime? LeaseUntilUtc { get; set; }
        public Guid? LeaseToken { get; set; }
        public DateTime? FailedAtUtc { get; set; }

        public virtual ExamPracticeArtifact Artifact { get; set; }
    }

    /// <summary>
    /// Phản ánh lỗi câu hỏi/đáp án từ học sinh (có thể gửi ngay trong lúc đang thi hoặc sau khi nộp bài) để giáo viên xử lý.
    /// </summary>
    public class QuestionIssueReport
    {
        public int Id { get; set; }

        public int QuestionId { get; set; }
        public int? ExamId { get; set; }
        public int? AttemptId { get; set; }
        public int SchoolId { get; set; }
        public int ReporterStudentId { get; set; }

        public QuestionIssueType IssueType { get; set; } = QuestionIssueType.WrongAnswerKey;
        public string Description { get; set; }
        public QuestionIssueStatus Status { get; set; } = QuestionIssueStatus.Open;
        public bool ReportedDuringExam { get; set; }

        public string TeacherNote { get; set; }
        public int? ResolvedByTeacherId { get; set; }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime? ResolvedAtUtc { get; set; }

        public virtual Question Question { get; set; }
        public virtual Exam Exam { get; set; }
        public virtual ExamAttempt Attempt { get; set; }
        public virtual AppUser ReporterStudent { get; set; }
        public virtual AppUser ResolvedByTeacher { get; set; }
    }

    /// <summary>
    /// Tiến độ ôn tập câu làm sai của từng học sinh (độc lập hoàn toàn với điểm kiểm tra chính thức).
    /// </summary>
    public class StudentWrongQuestionProgress
    {
        public int Id { get; set; }

        public int StudentId { get; set; }
        public int QuestionId { get; set; }

        public int PracticeAttempts { get; set; }
        public int CorrectPracticeCount { get; set; }
        public bool IsMastered { get; set; }

        public DateTime LastWrongAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime? LastPracticedAtUtc { get; set; }
        // Unknown for pre-migration progress. Never infer mastery from timestamps alone.
        public int? LastPracticedSnapshotAnswerId { get; set; }

        public virtual AppUser Student { get; set; }
        public virtual Question Question { get; set; }
    }
}