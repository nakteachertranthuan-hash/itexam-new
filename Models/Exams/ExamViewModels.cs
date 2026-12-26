using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Helpers;

namespace itexam_v2.Models.Exams
{
    /// <summary>
    /// Thông tin tóm tắt của một đề kiểm tra hiển thị trên danh sách của Học sinh.
    /// </summary>
    public class ExamCatalogItemViewModel
    {
        public int ExamId { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public GradeLevel Grade { get; set; }
        public int DurationMinutes { get; set; }
        public int TotalQuestions { get; set; }
        public int MaxAttempts { get; set; }

        /// <summary>
        /// Số lượt học sinh hiện tại đã thực hiện đề này.
        /// </summary>
        public int UsedAttempts { get; set; }

        /// <summary>
        /// Điểm cao nhất học sinh đạt được trong các lần làm bài trước (Null nếu chưa thi).
        /// </summary>
        public decimal? HighestScore { get; set; }
        public bool AllowStudentViewResult { get; set; }
        public int? LatestResultAttemptId { get; set; }
        public bool HasExpiredAttempt { get; set; }

        /// <summary>
        /// Đánh dấu học sinh đang có một lượt làm bài dở dang chưa nộp.
        /// </summary>
        public bool HasActiveAttempt { get; set; }
        /// <summary>
        /// Cho biết đề kiểm tra này có yêu cầu nhập Mã kỳ thi trước khi vào làm bài hay không.
        /// </summary>
        public bool RequiresAccessCode { get; set; }
    }

    /// <summary>
    /// Dữ liệu một câu hỏi gửi xuống trình duyệt cho học sinh làm bài (Tuyệt đối không chứa AnswerKeyJson).
    /// </summary>
    public class ExamQuestionClientViewModel
    {
        public int QuestionId { get; set; }
        public int DisplayOrder { get; set; }
        public QuestionType QuestionType { get; set; }
        public decimal? MaxScore { get; set; }
        public string ContentHtml { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa phương án lựa chọn đã được trộn qua IQuestionStrategy.
        /// </summary>
        public string ClientOptionsJson { get; set; }

        /// <summary>
        /// Câu trả lời học sinh đã lưu nháp trước đó (phục vụ khôi phục bài làm khi F5 hoặc mất kết nối).
        /// </summary>
        public string SavedStudentAnswerJson { get; set; }
        public string SavedAnswerVersion { get; set; }
        public bool IsFlagged { get; set; }
    }

    /// <summary>
    /// Toàn bộ tờ đề thi và trạng thái thời gian của lượt làm bài hiện tại.
    /// </summary>
    public class ExamPaperViewModel
    {
        public int AttemptId { get; set; }
        public int StudentId { get; set; }
        public bool IsFinalized { get; set; }
        public bool IsPreviewMode { get; set; }
        public bool FocusMonitoringEnabled { get; set; }
        public bool PreviewIsPublished { get; set; }
        public int ExamId { get; set; }
        public string ExamTitle { get; set; }
        public int AttemptNumber { get; set; }
        public int DurationMinutes { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime ExpiresAt { get; set; }

        /// <summary>
        /// Số giây còn lại tính chuẩn từ đồng hồ Server (tránh lỗi đồng hồ máy tính học sinh bị chạy sai).
        /// </summary>
        public int RemainingSeconds { get; set; }

        public List<ExamQuestionClientViewModel> Questions { get; set; } = new List<ExamQuestionClientViewModel>();
    }

    /// <summary>
    /// Dữ liệu gửi lên từ AJAX khi học sinh chọn/thay đổi đáp án của 1 câu hỏi (Auto-save).
    /// </summary>
    public class SaveAnswerInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        [Required]
        public int? QuestionId { get; set; }

        /// <summary>
        /// Chuỗi JSON biểu diễn câu trả lời của học sinh theo đúng định dạng từng loại câu hỏi.
        /// </summary>
        [AllowHtml] // Strict bounded JSON schema and escaped output are enforced by the service.
        public string StudentAnswerJson { get; set; }

        // Required for writes; optional on the model so timeout submission can preserve stored answers
        // when an outdated client omits its revision.
        public long? ExpectedAnswerRevision { get; set; }
    }

    public class LogFocusEventsInputModel
    {
        public int AttemptId { get; set; }
        public List<ExamFocusEventInputModel> Events { get; set; }

        [AllowHtml]
        public string EventsJson { get; set; }
    }

    public class ExamFocusEventInputModel
    {
        public string ClientEventId { get; set; }
        public string EventType { get; set; }
        public DateTimeOffset? OccurredAtUtc { get; set; }
        public int? DurationSeconds { get; set; }

        [AllowHtml]
        public string Note { get; set; }
    }

    /// <summary>
    /// Dữ liệu gửi lên khi học sinh gắn/bỏ cờ "Cần xem lại" cho một câu hỏi trong lúc đang thi.
    /// </summary>
    public class ToggleFlagQuestionInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        [Required]
        public int? QuestionId { get; set; }

        public bool IsFlagged { get; set; }
    }

    /// <summary>
    /// Dữ liệu chấm thử trong bộ nhớ cho giáo viên ở chế độ Xem thử đề (không ghi DB).
    /// </summary>
    public class TeacherPreviewGradeInputModel
    {
        [Range(1, int.MaxValue)]
        public int ExamId { get; set; }

        public List<TeacherPreviewAnswerItem> Answers { get; set; } = new List<TeacherPreviewAnswerItem>();
    }

    public class TeacherPreviewAnswerItem
    {
        public int QuestionId { get; set; }
        [AllowHtml] // Strict bounded JSON schema and escaped output are enforced by the service.
        public string StudentAnswerJson { get; set; }
    }

    public class TeacherPreviewQuestionGradeViewModel
    {
        public int QuestionId { get; set; }
        public bool IsCorrect { get; set; }
        public bool RequiresManualGrading { get; set; }
        public decimal EarnedScore { get; set; }
        public decimal MaxScore { get; set; }
        public string ExplanationHtml { get; set; }
    }

    public class TeacherPreviewGradeResultViewModel
    {
        public int ExamId { get; set; }
        public decimal TotalScore { get; set; }
        public decimal MaxPossibleScore { get; set; }
        public int CorrectCount { get; set; }
        public int TotalQuestions { get; set; }
        public int ManualGradingCount { get; set; }
        public List<TeacherPreviewQuestionGradeViewModel> Details { get; set; } = new List<TeacherPreviewQuestionGradeViewModel>();
    }

    public class ExamSubmissionReceipt
    {
        public int AttemptId { get; set; }
        public decimal? TotalScore { get; set; }
        public decimal? MaxPossibleScore { get; set; }
    }

    /// <summary>
    /// Dữ liệu gửi lên khi học sinh bấm nút "Nộp bài" hoặc khi hết giờ làm bài.
    /// </summary>
    public class SubmitExamInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        public bool IsTimeoutAutoSubmit { get; set; }

        [AllowHtml]
        public string FocusEventsJson { get; set; }

        /// <summary>
        /// Danh sách toàn bộ câu trả lời trên màn hình gửi kèm lúc nộp bài để đảm bảo không sót câu nào.
        /// </summary>
        public List<SaveAnswerInputModel> FinalAnswers { get; set; } = new List<SaveAnswerInputModel>();
    }

    /// <summary>
    /// Kết quả chấm điểm của từng câu hỏi sau khi đã nộp bài.
    /// </summary>
    public class ExamQuestionReviewViewModel
    {
        public bool HistoricalContentUnavailable { get; set; }
        public int QuestionId { get; set; }
        public int DisplayOrder { get; set; }
        public QuestionType QuestionType { get; set; }
        public string ContentHtml { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa danh sách phương án gốc để tái hiện giao diện câu hỏi.
        /// </summary>
        public string OptionsJson { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa đáp án chuẩn (Chỉ nạp sau khi lượt thi đã kết thúc).
        /// </summary>
        public string AnswerKeyJson { get; set; }

        /// <summary>
        /// Chuỗi JSON chứa câu trả lời thực tế của học sinh.
        /// </summary>
        public string StudentAnswerJson { get; set; }

        public bool IsCorrect { get; set; }
        public decimal EarnedScore { get; set; }
        public decimal? MaxScore { get; set; }
        public string ExplanationHtml { get; set; }

        public bool RequiresManualGrading { get; set; }
        public bool IsManuallyGraded { get; set; }
        public bool IsPendingManualGrade => RequiresManualGrading && !IsManuallyGraded;
        public string TeacherFeedback { get; set; }
        public ExamPracticeArtifactSummary Artifact { get; set; }
    }

    public class ExamPracticeArtifactSummary
    {
        public int QuestionId { get; set; }
        public WorkspaceAppType AppType { get; set; }
        public string CloudFileId { get; set; }
        public bool HasDriveFile { get; set; }
        public bool HasPrivateDriveFile { get; set; }
        public bool HasContent { get; set; }
        public string ContentType { get; set; }
        public DateTime? CapturedAt { get; set; }
        public DateTime? DriveLockedAt { get; set; }
        public DateTime? DriveVerifiedAtUtc { get; set; }
        public DateTime? SubmittedViewerVerifiedAtUtc { get; set; }
        public string SubmittedViewerError { get; set; }
        public string CaptureError { get; set; }
        // A persisted artifact whose school/student disagrees with its attempt is never
        // evidence for grading and must not reveal any file metadata.
        public bool ScopeMismatch { get; set; }

        public bool HasPdfSnapshot => !ScopeMismatch && AppType != WorkspaceAppType.DrawIO && HasContent;
        public bool HasArchivedPdfPreview => !ScopeMismatch && HasPdfSnapshot && ContentType == "application/pdf" &&
            CapturedAt.HasValue && CaptureError == null;
        public bool HasVerifiedOriginal => !ScopeMismatch && HasPrivateDriveFile && DriveLockedAt.HasValue && DriveVerifiedAtUtc.HasValue &&
            string.IsNullOrWhiteSpace(CaptureError);

        // DriveVerifiedAtUtc has an explicit UTC verification writer. The legacy
        // DriveLockedAt/CapturedAt values are deliberately not converted.
        public string DriveVerifiedAtVietnamText => HasVerifiedOriginal
            ? VerifiedUtcInstant.FormatKnownUtcColumnForVietnam(DriveVerifiedAtUtc, "HH:mm:ss dd/MM/yyyy")
            : null;

        public string OriginalViewUrl
        {
            get
            {
                if (!HasVerifiedOriginal || !SubmittedViewerVerifiedAtUtc.HasValue ||
                    !string.IsNullOrWhiteSpace(SubmittedViewerError) || string.IsNullOrWhiteSpace(CloudFileId))
                    return null;
                switch (AppType)
                {
                    case WorkspaceAppType.GoogleDocs:
                        return "https://docs.google.com/document/d/" + Uri.EscapeDataString(CloudFileId.Trim()) + "/view";
                    case WorkspaceAppType.GoogleSheets:
                        return "https://docs.google.com/spreadsheets/d/" + Uri.EscapeDataString(CloudFileId.Trim()) + "/view";
                    case WorkspaceAppType.GoogleSlides:
                        return "https://docs.google.com/presentation/d/" + Uri.EscapeDataString(CloudFileId.Trim()) + "/view";
                    default:
                        return null;
                }
            }
        }

        /// <summary>
        /// Ảnh PNG chỉ nhận trong giờ thi; bài Google Drive phải có tệp gốc riêng tư đã khóa và xác minh.
        /// </summary>
        public bool IsVerifiedOnTime => !ScopeMismatch && string.IsNullOrWhiteSpace(CaptureError) &&
            (AppType == WorkspaceAppType.DrawIO
                ? HasContent
                : HasVerifiedOriginal);

        /// <summary>
        /// Học sinh đã làm trên Drive nhưng chưa có bản đúng giờ đã xác minh: không được chấm, điểm giữ chờ xử lý sự cố.
        /// </summary>
        public bool BlocksGrading => ScopeMismatch || ((HasDriveFile || HasPdfSnapshot) && !IsVerifiedOnTime);
    }

    public class ExamPracticeWorkspaceViewModel
    {
        public int QuestionId { get; set; }
        public WorkspaceAppType AppType { get; set; }
        public string WorkspaceUrl { get; set; }
        public DateTime? UploadedAt { get; set; }
        public bool Preparing { get; set; }
    }

    public class ExamPracticeArtifactFile
    {
        public byte[] Content { get; set; }
        public string ContentType { get; set; }
    }

    public class PracticeGradeInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        [Required]
        public int? QuestionId { get; set; }

        public decimal Score { get; set; }

        [StringLength(2000, ErrorMessage = "Nhận xét không vượt quá 2000 ký tự.")]
        public string TeacherFeedback { get; set; }
    }

    public class ExamPracticeGradeQuestionViewModel
    {
        public int QuestionId { get; set; }
        public int DisplayOrder { get; set; }
        public string Title { get; set; }
        public decimal? Score { get; set; }
        public decimal? MaxScore { get; set; }
        public string TeacherFeedback { get; set; }
        public string BlockReason { get; set; }
        public bool HasVerifiedOriginal { get; set; }
        public bool HasDrawing { get; set; }
    }

    public class ExamAttemptGradeInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        [Required]
        public string Score { get; set; }

        [StringLength(1000)]
        public string TeacherFeedback { get; set; }
    }

    public class VoidExamAttemptInputModel
    {
        [Required]
        public int? AttemptId { get; set; }

        [StringLength(1000)]
        public string VoidReason { get; set; }
    }

    /// <summary>
    /// Kết quả tổng hợp của một lượt thi sau khi hệ thống chấm điểm hoàn tất.
    /// </summary>
    public class ExamFocusEventViewModel
    {
        public string EventType { get; set; }
        public DateTime OccurredAtUtc { get; set; }
        // Display the stored UTC-clamped value, not a reconstruction of the original
        // browser event or correction of any legacy-local clamp provenance.
        public string OccurredAtVietnamText => VerifiedUtcInstant.FormatKnownUtcColumnForVietnam(OccurredAtUtc, "dd/MM/yyyy HH:mm:ss");
        public string OccurredAtUtcText => VerifiedUtcInstant.FromKnownUtcColumn(OccurredAtUtc)
            ?.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        public int? DurationSeconds { get; set; }
        public string Note { get; set; }
    }

    public class ExamAttemptResultViewModel
    {
        public bool ReceiptOnly { get; set; }
        /// <summary>Điểm và đáp án bị giữ lại theo thiết lập công bố của đề.</summary>
        public bool ResultWithheld { get; set; }
        public bool HistoricalReadOnly { get; set; }
        public DateTime? VoidedAtUtc { get; set; }
        public string VoidReason { get; set; }
        public int AttemptId { get; set; }
        public int ExamId { get; set; }
        public int? ClassId { get; set; }
        public string ExamTitle { get; set; }
        public string StudentFullName { get; set; }
        public string ClassName { get; set; }
        public int AttemptNumber { get; set; }
        public DateTime StartTime { get; set; }
        public DateTime? SubmittedAt { get; set; }
        public decimal TotalScore { get; set; }
        public decimal? MaxPossibleScore { get; set; }
        public DateTime? TeacherGradedAt { get; set; }
        public string TeacherFeedback { get; set; }
        public int FullyCorrectCount { get; set; }
        public int TotalQuestions { get; set; }
        public ExamAttemptStatus Status { get; set; }
        public bool FocusMonitoringEnabled { get; set; }
        public List<ExamFocusEventViewModel> FocusEvents { get; set; } = new List<ExamFocusEventViewModel>();

        /// <summary>
        /// Số câu thực hành chưa được giáo viên chấm; khi lớn hơn 0 thì TotalScore là điểm tạm tính.
        /// </summary>
        public int PendingManualCount { get; set; }
        public decimal PendingManualMaxScore { get; set; }
        public bool IsProvisional => PendingManualCount > 0;
        public decimal ProvisionalMaxScore => System.Math.Max(0m, (MaxPossibleScore ?? 0m) - PendingManualMaxScore);

        public List<ExamQuestionReviewViewModel> QuestionReviews { get; set; } = new List<ExamQuestionReviewViewModel>();
        public ExamPracticeNavigationViewModel PracticeNavigation { get; set; }

        public IEnumerable<ExamQuestionReviewViewModel> QuestionsForReview(bool practiceOnly)
        {
            return practiceOnly
                ? QuestionReviews.Where(q => q.QuestionType == QuestionType.CloudPractice || q.RequiresManualGrading)
                : QuestionReviews;
        }
    }

    public class PracticalGradingQueueViewModel
    {
        public List<int> Grades { get; set; } = new List<int>();
        public List<PracticalGradingExamViewModel> Exams { get; set; } = new List<PracticalGradingExamViewModel>();
        public List<PracticalGradingClassViewModel> Classes { get; set; } = new List<PracticalGradingClassViewModel>();
        public List<PracticalGradingAttemptViewModel> Attempts { get; set; } = new List<PracticalGradingAttemptViewModel>();
        public int? GradeLevel { get; set; }
        public int? ExamId { get; set; }
        public int? ClassId { get; set; }
    }

    public class PracticalGradingExamViewModel
    {
        public int ExamId { get; set; }
        public string Title { get; set; }
        public int PendingAttemptCount { get; set; }
    }

    public class PracticalGradingClassViewModel
    {
        public int ClassId { get; set; }
        public string ClassName { get; set; }
    }

    public class PracticalGradingAttemptViewModel
    {
        public int AttemptId { get; set; }
        public int AttemptNumber { get; set; }
        public string StudentName { get; set; }
        public int? ClassId { get; set; }
        public string ClassName { get; set; }
        public DateTime? SubmitTime { get; set; }
        public string SubmitTimeLabel => SubmitTime?.ToString("HH:mm dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        public int PendingPracticeCount { get; set; }
        public int TotalPracticeCount { get; set; }
        public decimal CurrentScore { get; set; }
        public decimal ProvisionalMaxScore { get; set; }
    }

    public class ExamPracticeNavigationViewModel
    {
        public int? ClassId { get; set; }
        public int? PrevAttemptId { get; set; }
        public string PrevStudentName { get; set; }
        public int? NextAttemptId { get; set; }
        public string NextStudentName { get; set; }
        public bool NextIsPending { get; set; }
        public int CurrentPosition { get; set; }
        public int TotalPracticeAttempts { get; set; }
        public int GradedPracticeAttempts { get; set; }
        public int PendingPracticeAttempts { get; set; }

        public static RouteValueDictionary ResultRouteValues(int attemptId, string returnUrl, bool practiceOnly)
        {
            var values = new RouteValueDictionary(new { id = attemptId, returnUrl });
            if (practiceOnly) values["practiceOnly"] = true;
            return values;
        }
    }

    public class SubmitQuestionIssueReportInputModel
    {
        [Range(1, int.MaxValue)]
        public int AttemptId { get; set; }

        [Range(1, int.MaxValue)]
        public int QuestionId { get; set; }

        public QuestionIssueType IssueType { get; set; } = QuestionIssueType.WrongAnswerKey;

        [AllowHtml]
        [Required(ErrorMessage = "Vui lòng mô tả ngắn gọn lỗi em phát hiện.")]
        [StringLength(1000, MinimumLength = 5, ErrorMessage = "Nội dung mô tả phải từ 5 đến 1000 ký tự.")]
        public string Description { get; set; }
    }

    public class QuestionIssueReportItemViewModel
    {
        public int Id { get; set; }
        public int QuestionId { get; set; }
        public QuestionType QuestionType { get; set; }
        public string QuestionSnippet { get; set; }
        public int SubjectId { get; set; }
        public string SubjectName { get; set; }
        public int? ExamId { get; set; }
        public string ExamTitle { get; set; }
        public string ReporterStudentName { get; set; }
        public string ReporterClassName { get; set; }
        public QuestionIssueType IssueType { get; set; }
        public string IssueTypeLabel { get; set; }
        public string Description { get; set; }
        public QuestionIssueStatus Status { get; set; }
        public string StatusLabel { get; set; }
        public bool ReportedDuringExam { get; set; }
        public string TeacherNote { get; set; }
        public string ResolvedByTeacherName { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? ResolvedAtUtc { get; set; }
    }

    public class QuestionIssueReportListViewModel
    {
        public int OpenCount { get; set; }
        public int InReviewCount { get; set; }
        public int ResolvedCount { get; set; }
        public int DismissedCount { get; set; }
        public List<QuestionIssueReportItemViewModel> Items { get; set; } = new List<QuestionIssueReportItemViewModel>();
    }

    public class UpdateQuestionIssueStatusInputModel
    {
        [Range(1, int.MaxValue)]
        public int ReportId { get; set; }

        public QuestionIssueStatus Status { get; set; }

        [AllowHtml]
        [StringLength(1000, ErrorMessage = "Ghi chú xử lý không được vượt quá 1000 ký tự.")]
        public string TeacherNote { get; set; }
    }

    // =========================================================================
    // ÔN TẬP CÂU LÀM SAI CỦA HỌC SINH (ĐỘC LẬP VỚI ĐIỂM CHÍNH THỨC)
    // =========================================================================

    public class WrongQuestionExamFilterItem
    {
        public int ExamId { get; set; }
        public string ExamTitle { get; set; }
        public int WrongCount { get; set; }
    }

    public class WrongQuestionPracticeItemViewModel
    {
        public int SnapshotAnswerId { get; set; }
        public int QuestionId { get; set; }
        public QuestionType QuestionType { get; set; }
        public string ContentHtml { get; set; }
        public string ClientOptionsJson { get; set; }
        public int LatestExamId { get; set; }
        public string LatestExamTitle { get; set; }
        public int WrongTimesInExams { get; set; }
        public DateTime LastWrongAt { get; set; }
        public int PracticeAttempts { get; set; }
        public int CorrectPracticeCount { get; set; }
        public bool IsMastered { get; set; }
    }

    public class WrongQuestionPracticePageViewModel
    {
        public int? SelectedExamId { get; set; }
        public bool IncludeMastered { get; set; }
        public int TotalWrongQuestions { get; set; }
        public int NeedReviewCount { get; set; }
        public int MasteredCount { get; set; }
        public List<WrongQuestionExamFilterItem> ExamFilters { get; set; } = new List<WrongQuestionExamFilterItem>();
        public List<WrongQuestionPracticeItemViewModel> Items { get; set; } = new List<WrongQuestionPracticeItemViewModel>();
    }

    public class WrongQuestionPracticeCheckInputModel
    {
        [Range(1, int.MaxValue)]
        public int QuestionId { get; set; }

        [Range(1, int.MaxValue)]
        public int SnapshotAnswerId { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn câu trả lời trước khi kiểm tra.")]
        [AllowHtml] // Strict bounded JSON schema and escaped output are enforced by the service.
        public string StudentAnswerJson { get; set; }
    }

    public class WrongQuestionPracticeCheckResultViewModel
    {
        public int SnapshotAnswerId { get; set; }
        public int QuestionId { get; set; }
        public bool IsCorrect { get; set; }
        public bool IsMastered { get; set; }
        public int PracticeAttempts { get; set; }
        public int CorrectPracticeCount { get; set; }
        public string ExplanationHtml { get; set; }
    }
}