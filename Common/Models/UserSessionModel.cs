using System;
using itexam_v2.Common.Enums;

namespace itexam_v2.Common.Models
{
    /// <summary>
    /// Đối tượng lưu trữ thông tin phiên đăng nhập hiện tại trong HttpContext.Session.
    /// Được đánh dấu [Serializable] để tương thích với cả chế độ InProc và Out-of-Process Session.
    /// </summary>
    [Serializable]
    public class UserSessionModel
    {
        /// <summary>
        /// Khóa chính người dùng trong bảng Users.
        /// </summary>
        public int UserId { get; set; }

        /// <summary>
        /// Tên đăng nhập nội bộ (hoặc email nếu tạo tự động từ Google).
        /// </summary>
        public string Username { get; set; }

        /// <summary>
        /// Họ và tên hiển thị.
        /// </summary>
        public string FullName { get; set; }

        /// <summary>
        /// Địa chỉ Email của người dùng.
        /// </summary>
        public string Email { get; set; }

        /// <summary>
        /// Quyền hạn chính (Admin, Teacher, Student).
        /// </summary>
        public UserRole Role { get; set; }

        /// <summary>
        /// Mã trường học (Null nếu là Admin hệ thống).
        /// </summary>
        public int? SchoolId { get; set; }

        /// <summary>
        /// Tên trường học hiển thị trên giao diện.
        /// </summary>
        public string SchoolName { get; set; }

        /// <summary>
        /// Mã lớp học (Dành riêng cho Học sinh; Null đối với Admin và Giáo viên).
        /// </summary>
        public int? ClassId { get; set; }

        /// <summary>
        /// Tên lớp học (Ví dụ: 6A1, 8A2).
        /// </summary>
        public string ClassName { get; set; }

        /// <summary>
        /// Khối lớp hiện tại của học sinh (Suy ra từ bảng Classes để lọc Bài học, Thực hành, Kiểm tra).
        /// </summary>
        public GradeLevel? Grade { get; set; }

        /// <summary>
        /// Phương thức đăng nhập của phiên hiện tại (Local hoặc Google).
        /// </summary>
        public AuthProviderType AuthProvider { get; set; }
        internal string VerifiedGoogleSubject { get; set; }
        internal string VerifiedGoogleEmail { get; set; }
        internal bool ShouldPromptTeacherGoogleLink { get; set; }

        /// <summary>
        /// Mã dấu vân tay bảo mật. Dùng để đối chiếu với cột SecurityStamp trong bảng Users
        /// nhằm phát hiện đăng nhập chồng chéo hoặc thay đổi mật khẩu/quyền hạn.
        /// </summary>
        public string SecurityStamp { get; set; }

        /// <summary>
        /// Object key ảnh đại diện trên Cloudflare R2 (chỉ lưu mã tệp).
        /// </summary>
        public string AvatarKey { get; set; }

        public bool HasAvatar => !string.IsNullOrWhiteSpace(AvatarKey);

        /// <summary>
        /// Mã phiên bản ngắn gắn vào query string ảnh đại diện để trình duyệt tải lại ảnh mới ngay sau khi đổi.
        /// </summary>
        public string AvatarVersion => string.IsNullOrWhiteSpace(AvatarKey)
            ? string.Empty
            : ((uint)AvatarKey.GetHashCode()).ToString("x");

        /// <summary>
        /// Đánh dấu tài khoản đã có đủ thông tin Trường/Lớp hay chưa (đặc biệt khi mới tạo qua Google).
        /// </summary>
        public bool IsProfileCompleted { get; set; }

        /// <summary>
        /// Thời điểm gần nhất phiên này được đối chiếu lại với cơ sở dữ liệu.
        /// </summary>
        public DateTime LastVerifiedAt { get; set; }

        // --- Các thuộc tính hỗ trợ kiểm tra nhanh ---

        public bool IsAdmin => Role == UserRole.Admin;
        public bool IsTeacher => Role == UserRole.Teacher;
        public bool IsStudent => Role == UserRole.Student;

        /// <summary>
        /// Kiểm tra xem người dùng hiện tại có quyền truy cập học liệu của một Khối (Grade) cụ thể hay không.
        /// Admin và Giáo viên có quyền xem tất cả các khối; Học sinh chỉ được truy cập đúng khối của mình.
        /// </summary>
        public bool CanAccessGrade(GradeLevel targetGrade)
        {
            if (IsAdmin || IsTeacher)
            {
                return true;
            }

            return IsStudent && Grade.HasValue && Grade.Value == targetGrade;
        }
        public int? SubjectId { get; set; }
    }
}