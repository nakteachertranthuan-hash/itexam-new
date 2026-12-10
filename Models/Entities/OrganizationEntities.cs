using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Entities
{
    /// <summary>
    /// Thực thể Trường học.
    /// </summary>
    public class School
    {
        public int Id { get; set; }
        public string SchoolCode { get; set; }
        public string SchoolName { get; set; }
        public string Address { get; set; }
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual ICollection<SchoolClass> Classes { get; set; } = new HashSet<SchoolClass>();
        public virtual ICollection<AppUser> Users { get; set; } = new HashSet<AppUser>();
    }

    /// <summary>
    /// Thực thể Lớp học (Đặt tên SchoolClass để tránh trùng từ khóa 'class' của C#, ánh xạ xuống bảng Classes).
    /// </summary>
    public class SchoolClass
    {
        public const int DefaultMaxStudents = 35;

        internal static string GetSchoolYear(DateTime date)
        {
            int firstYear = date.Month >= 8 ? date.Year : date.Year - 1;
            return $"{firstYear}-{firstYear + 1}";
        }

        public int Id { get; set; }
        public int SchoolId { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public int MaxStudents { get; set; } = DefaultMaxStudents;
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual School School { get; set; }
        public virtual ICollection<AppUser> Students { get; set; } = new HashSet<AppUser>();
        public virtual ICollection<TeacherClassAssignment> TeacherAssignments { get; set; } = new HashSet<TeacherClassAssignment>();
        public virtual ICollection<StudentClassHistory> ClassHistories { get; set; } = new HashSet<StudentClassHistory>();
    }
    /// <summary>
    /// Thực thể Môn học (VD: Tin học, Tiếng Anh) giúp mở rộng hệ thống đa môn học.
    /// </summary>
    public class Subject
    {
        public int Id { get; set; }
        public string SubjectCode { get; set; }
        public string SubjectName { get; set; }
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual ICollection<AppUser> Teachers { get; set; } = new HashSet<AppUser>();
        public virtual ICollection<TeacherClassAssignment> TeacherAssignments { get; set; } = new HashSet<TeacherClassAssignment>();
    }

    /// <summary>
    /// Thực thể Phân công Giáo viên phụ trách Lớp học theo Môn học và Năm học.
    /// </summary>
    public class TeacherClassAssignment
    {
        public int Id { get; set; }
        public int TeacherId { get; set; }
        public int ClassId { get; set; }
        public int SubjectId { get; set; }

        /// <summary>
        /// Năm học áp dụng (đồng bộ với SchoolClass.SchoolYear, VD: "2026-2027").
        /// </summary>
        public string SchoolYear { get; set; }

        public bool IsActive { get; set; } = true;
        public DateTime AssignedAt { get; set; } = DateTime.Now;
        public int? AssignedByUserId { get; set; }

        // Navigation properties
        public virtual AppUser Teacher { get; set; }
        public virtual SchoolClass SchoolClass { get; set; }
        public virtual Subject Subject { get; set; }
        public virtual AppUser AssignedByUser { get; set; }
    }

    /// <summary>
    /// Thực thể Tài khoản người dùng (Admin, Giáo viên, Học sinh).
    /// </summary>
    public class AppUser
    {
        public int Id { get; set; }
        public string Username { get; set; }

        /// <summary>
        /// Cho phép Null khi người dùng đăng nhập lần đầu qua Google mà chưa đặt mật khẩu nội bộ.
        /// </summary>
        public string PasswordHash { get; set; }

        public string FullName { get; set; }
        public string Email { get; set; }
        public UserRole Role { get; set; }

        public int? SchoolId { get; set; }
        public int? ClassId { get; set; }
        public int? SubjectId { get; set; }
        public virtual Subject Subject { get; set; }
        public virtual ICollection<TeacherClassAssignment> TeacherAssignments { get; set; } = new HashSet<TeacherClassAssignment>();

        /// <summary>
        /// Mã bảo mật phiên dùng để đối chiếu với UserSessionModel khi kiểm tra chéo với DB.
        /// </summary>
        public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
        public string ActiveSessionStamp { get; set; }
        public DateTime? ActiveSessionLastActivityAt { get; set; }
        public DateTime? LastSeenAt { get; set; }
        public bool GoogleLinkPromptHandled { get; set; }

        /// <summary>
        /// Băm mã kích hoạt dùng một lần của tài khoản nhập từ Excel; khác null nghĩa là chưa kích hoạt và không đăng nhập bằng mật khẩu được.
        /// </summary>
        public string ActivationCodeHash { get; set; }

        /// <summary>
        /// Object key ảnh đại diện trên Cloudflare R2 (chỉ lưu mã tệp, không lưu URL trực tiếp).
        /// </summary>
        public string AvatarKey { get; set; }

        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime? UpdatedAt { get; set; }

        // Navigation properties
        public virtual School School { get; set; }
        public virtual SchoolClass SchoolClass { get; set; }
        public virtual ICollection<UserLogin> UserLogins { get; set; } = new HashSet<UserLogin>();
        public virtual ICollection<StudentClassHistory> ClassHistories { get; set; } = new HashSet<StudentClassHistory>();
        public virtual ICollection<PasswordResetToken> PasswordResetTokens { get; set; } = new HashSet<PasswordResetToken>();
    }

    /// <summary>
    /// Lịch sử phân lớp của học sinh theo từng năm học (giữ nguyên dữ liệu lớp cũ khi lên lớp/chuyển lớp/tốt nghiệp).
    /// </summary>
    public class StudentClassHistory
    {
        public int Id { get; set; }
        public int StudentId { get; set; }
        public int ClassId { get; set; }
        public int SchoolId { get; set; }
        public string SchoolYear { get; set; }
        public GradeLevel Grade { get; set; }
        public DateTime EffectiveFrom { get; set; } = DateTime.Now;
        public DateTime? EffectiveTo { get; set; }
        public StudentClassHistoryStatus Status { get; set; } = StudentClassHistoryStatus.Active;
        public string RolloverBatchId { get; set; }
        public string Note { get; set; }
        public int? CreatedByUserId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // Navigation properties
        public virtual AppUser Student { get; set; }
        public virtual SchoolClass SchoolClass { get; set; }
        public virtual School School { get; set; }
        public virtual AppUser CreatedByUser { get; set; }
    }

    /// <summary>
    /// Thực thể Liên kết đăng nhập bên thứ ba (Google OAuth).
    /// </summary>
    public class UserLogin
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public AuthProviderType Provider { get; set; }

        /// <summary>
        /// Mã định danh duy nhất từ Google (Sub / NameIdentifier).
        /// </summary>
        public string ProviderKey { get; set; }

        public string ProviderEmail { get; set; }
        public DateTime LinkedAt { get; set; } = DateTime.Now;

        // Navigation property
        public virtual AppUser User { get; set; }
    }

    /// <summary>
    /// Mã xác minh khôi phục mật khẩu gửi qua email Google đã liên kết.
    /// Chỉ lưu giá trị băm SHA-256 của mã OTP và phiên đặt lại mật khẩu.
    /// </summary>
    public class PasswordResetToken
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public string VerifiedEmail { get; set; }
        public string CodeHash { get; set; }
        public string ResetSessionTokenHash { get; set; }
        public int FailedAttempts { get; set; } = 0;
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? VerifiedAtUtc { get; set; }
        public DateTime? ResetSessionExpiresAtUtc { get; set; }
        public DateTime? UsedAtUtc { get; set; }
        public bool IsRevoked { get; set; } = false;

        public virtual AppUser User { get; set; }
    }

}