using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Entities
{
    /// <summary>
    /// Thực thể Chủ đề / Đề bài thực hành theo Khối.
    /// </summary>
    public class PracticeTopic
    {
        public int Id { get; set; }
        public GradeLevel Grade { get; set; }
        public string Title { get; set; }
        public string InstructionsHtml { get; set; }
        public string InstructionFileId { get; set; }
        public string InstructionFileName { get; set; }
        public WorkspaceAppType AppType { get; set; }

        /// <summary>
        /// ID file mẫu trên Google Drive của Service Account (Nếu GV muốn copy từ file mẫu cho HS).
        /// </summary>
        public string TemplateFileId { get; set; }
        public string UploadedTemplateName { get; set; }

        public int DefaultDurationMinutes { get; set; } = 45;
        public bool IsPublished { get; set; } = true;

        public int CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual AppUser CreatedByUser { get; set; }
        public virtual ICollection<StudentPractice> StudentPractices { get; set; } = new HashSet<StudentPractice>();
        /// <summary>
        /// Môn học của học liệu (Mặc định 1 = Tin học).
        /// </summary>
        public int SubjectId { get; set; } = 1;
        /// <summary>
        /// Phạm vi Trường học sở hữu học liệu (Null = học liệu mẫu dùng chung toàn hệ thống).
        /// </summary>
        public int? SchoolId { get; set; }

        // Bổ sung vào phần Navigation properties của cả 4 lớp:
        public virtual School School { get; set; }
        public virtual Subject Subject { get; set; }
    }

    /// <summary>
    /// Thực thể Bài thực hành đám mây do từng học sinh tự quản lý.
    /// </summary>
    public class StudentPractice
    {
        public int Id { get; set; }
        public int? TopicId { get; set; }
        public int StudentId { get; set; }
        public int? ClassId { get; set; }
        public string PracticeTitle { get; set; }
        public WorkspaceAppType AppType { get; set; }

        /// <summary>
        /// ID của file thực tế trên Google Drive do Service Account khởi tạo.
        /// </summary>
        public string CloudFileId { get; set; }
        public string FileUrl { get; set; }
        public string EmbedUrl { get; set; }

        /// <summary>
        /// Trạng thái quyền hiện tại (AnyoneCanEdit khi đang làm -> AnyoneViewOnly khi đóng bài).
        /// </summary>
        public WorkspaceAccessMode AccessMode { get; set; } = WorkspaceAccessMode.AnyoneCanEdit;

        /// <summary>
        /// Quyền Google Drive của học sinh; tiền tố u: đánh dấu tệp do hệ thống quản lý.
        /// </summary>
        public string PermissionId { get; set; }

        internal const string PrivatePermissionPrefix = "u:";
        internal const string LinkPermissionPrefix = PrivatePermissionPrefix + "link:";
        public bool UsesPrivateStorage => PermissionId != null &&
            PermissionId.StartsWith(PrivatePermissionPrefix, StringComparison.Ordinal) &&
            PermissionId.Length > PrivatePermissionPrefix.Length;

        /// <summary>
        /// Bài Google đang chờ hàng đợi Drive tạo tệp; học sinh thấy "Đang chuẩn bị tệp…".
        /// </summary>
        public bool IsPreparingFile => AppType != WorkspaceAppType.DrawIO && string.IsNullOrEmpty(CloudFileId) &&
            PermissionId == null;

        public DateTime? EditExpiresAt { get; set; }

        /// <summary>
        /// Mã duy nhất của lần mở bài draw.io gần nhất; lệnh đóng tự động của trang cũ mang mã khác sẽ bị bỏ qua.
        /// </summary>
        public Guid? WorkspaceOpenId { get; set; }

        /// <summary>
        /// Phiên bản lưu trữ chốt lúc tạo bài: 1 = cách cũ (tệp ở thư mục gốc, ảnh draw.io trong CSDL),
        /// 2 = thư mục theo trường/bài/lớp, ảnh draw.io là tệp PNG riêng tư trên Drive.
        /// </summary>
        public int StorageVersion { get; set; } = PracticeStorageVersions.V1;

        /// <summary>
        /// Tệp PNG riêng tư trên Drive của bài draw.io lưu trữ phiên bản 2.
        /// </summary>
        public string DrawingFileId { get; set; }

        public PracticeStatus Status { get; set; } = PracticeStatus.InProgress;
        public string TeacherComment { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? ClosedOrSubmittedAt { get; set; }

        // Navigation properties
        public virtual PracticeTopic Topic { get; set; }
        public virtual AppUser Student { get; set; }
        public virtual SchoolClass SchoolClass { get; set; }
        // Kết quả chấm điểm & nhận xét của Giáo viên
        public decimal? Score { get; set; }
        public string TeacherFeedback { get; set; }
        public DateTime? GradedAt { get; set; }
        public int? GradedByUserId { get; set; }

        // Navigation property tới tài khoản Giáo viên đã chấm
        public virtual AppUser GradedByUser { get; set; }
    }

    public static class PracticeStorageVersions
    {
        public const int V1 = 1;
        public const int V2 = 2;
    }

    /// <summary>
    /// Thư mục Drive của lưu trữ phiên bản 2, nhận diện bằng mã trường/bài/lớp (FolderKey), không theo tên.
    /// </summary>
    public class PracticeDriveFolder
    {
        public int Id { get; set; }
        public string FolderKey { get; set; }
        public string FolderId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    /// <summary>
    /// Ảnh PNG sơ đồ draw.io học sinh nộp cho bài thực hành; tách bảng riêng để danh sách bài làm không tải dữ liệu ảnh.
    /// </summary>
    public class StudentPracticeImage
    {
        public int PracticeId { get; set; }
        public byte[] Content { get; set; }
        public string ContentType { get; set; }
        public DateTime UploadedAt { get; set; } = DateTime.Now;

        public virtual StudentPractice Practice { get; set; }
    }

    /// <summary>
    /// Quyền xem tạm thời (reader) cấp cho đúng giáo viên chấm bài trên tệp Google Drive gốc đã khóa của học sinh.
    /// Theo dõi để thu hồi ngay khi giáo viên hết thẩm quyền (đổi phân công, chuyển trường, khóa tài khoản, đăng xuất hoặc hết hạn).
    /// </summary>
    public class PracticeGradingGrant
    {
        public int Id { get; set; }
        public int TeacherUserId { get; set; }
        public string TeacherGoogleEmail { get; set; }
        public string CloudFileId { get; set; }
        public string DrivePermissionId { get; set; }
        public int? ExamAttemptId { get; set; }
        public int? ExamQuestionId { get; set; }
        public int? StudentPracticeId { get; set; }
        public int SchoolId { get; set; }
        public int StudentId { get; set; }
        public int? ClassId { get; set; }
        public int SubjectId { get; set; }
        public DateTime GrantedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? RevocationRequestedAtUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
        public string RevocationReason { get; set; }
    }

    public enum PracticeDriveJobKind
    {
        CreateExamFile = 1,
        CreatePracticeFile = 2,
        LockPracticeFile = 3,
        ShareSubmittedPracticeFile = 4,
        ReopenExamFile = 5,
        ReopenPracticeFile = 6
    }

    /// <summary>
    /// Việc Google Drive lưu trong SQL Server (tạo tệp bài làm, khóa tệp khi hết giờ), chạy ngoài giao dịch SQL
    /// và vẫn còn sau khi IIS khởi động lại app pool. DriveRequestKey gắn vào tệp Drive để lần chạy lại tìm thấy tệp đã tạo thay vì tạo tệp trùng.
    /// </summary>
    public class PracticeDriveJob
    {
        public int Id { get; set; }
        public PracticeDriveJobKind Kind { get; set; }
        public int TargetId { get; set; }
        public string TemplateFileId { get; set; }
        public string FileName { get; set; }
        public string StudentEmail { get; set; }
        public string DriveRequestKey { get; set; }
        public int Attempts { get; set; }
        public DateTime? AvailableAtUtc { get; set; }
        public DateTime? LeaseUntilUtc { get; set; }
        public Guid? LeaseToken { get; set; }
        public DateTime? FailedAtUtc { get; set; }
        public string LastError { get; set; }
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
