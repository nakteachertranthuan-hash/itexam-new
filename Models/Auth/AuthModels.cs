using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Auth
{
    /// <summary>
    /// Dữ liệu chuẩn hóa sau khi xác thực thành công qua một IAuthProvider (Local hoặc Google).
    /// </summary>
    public class AuthIdentityResult
    {
        public AuthProviderType Provider { get; set; }

        /// <summary>
        /// Với Local là Username/Email; với Google là mã định danh duy nhất 'sub' (Subject).
        /// </summary>
        public string ProviderKey { get; set; }
        public string Email { get; set; }
        public string FullName { get; set; }

        /// <summary>
        /// Chỉ dùng khi xác thực Local để đối chiếu mật khẩu.
        /// </summary>
        public string RawPassword { get; set; }
    }

    /// <summary>
    /// Yêu cầu đầu vào gửi tới IAuthProvider.
    /// </summary>
    public class AuthCredentialRequest
    {
        public string UsernameOrEmail { get; set; }
        public string Password { get; set; }
        public string GoogleIdToken { get; set; }
    }

    /// <summary>
    /// ViewModel đăng nhập bằng tài khoản nội bộ.
    /// </summary>
    public class LoginViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập hoặc Email.")]
        [StringLength(150)]
        public string UsernameOrEmail { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu.")]
        [DataType(DataType.Password)]
        public string Password { get; set; }

        public string ReturnUrl { get; set; }
    }

    /// <summary>
    /// ViewModel học sinh tự đăng ký tài khoản trên Frontend.
    /// </summary>
    public class RegisterViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập.")]
        [RegularExpression(@"^[a-zA-Z0-9_.\-]{4,50}$", ErrorMessage = "Tên đăng nhập gồm 4-50 ký tự chữ, số hoặc dấu gạch dưới.")]
        public string Username { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập họ và tên.")]
        [StringLength(150, ErrorMessage = "Họ và tên không vượt quá 150 ký tự.")]
        public string FullName { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập địa chỉ Email.")]
        [EmailAddress(ErrorMessage = "Địa chỉ Email không đúng định dạng.")]
        [StringLength(150)]
        public string Email { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu.")]
        [StringLength(100, MinimumLength = 6, ErrorMessage = "Mật khẩu phải có từ 6 ký tự trở lên.")]
        [DataType(DataType.Password)]
        public string Password { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Compare("Password", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn trường học.")]
        public int SchoolId { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn lớp học.")]
        public int ClassId { get; set; }
    }

    /// <summary>
    /// ViewModel cập nhật Trường và Lớp bắt buộc cho Học sinh đăng nhập lần đầu bằng Google.
    /// </summary>
    public class CompleteProfileViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập họ và tên đầy đủ.")]
        [StringLength(150)]
        public string FullName { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn trường học của bạn.")]
        public int SchoolId { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn lớp học của bạn.")]
        public int ClassId { get; set; }
    }

    /// <summary>
    /// ViewModel cho phép tài khoản tạo từ Google thiết lập thêm mật khẩu nội bộ (Local).
    /// </summary>
    public class ActivateAccountViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập.")]
        [StringLength(100)]
        public string Username { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập mã kích hoạt.")]
        [StringLength(20)]
        public string ActivationCode { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
        [StringLength(100, MinimumLength = 6, ErrorMessage = "Mật khẩu phải có ít nhất 6 ký tự.")]
        [DataType(DataType.Password)]
        public string NewPassword { get; set; }

        [Compare("NewPassword", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; }
    }

    public class SetLocalPasswordViewModel
    {
        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
        [StringLength(100, MinimumLength = 6, ErrorMessage = "Mật khẩu phải có ít nhất 6 ký tự.")]
        [DataType(DataType.Password)]
        public string NewPassword { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Compare("NewPassword", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; }
    }

    public class ChangePasswordViewModel
    {
        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu hiện tại.")]
        [DataType(DataType.Password)]
        public string CurrentPassword { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
        [StringLength(100, MinimumLength = 6, ErrorMessage = "Mật khẩu mới phải có ít nhất 6 ký tự.")]
        [DataType(DataType.Password)]
        public string NewPassword { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Compare("NewPassword", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; }
    }

    public class AccountProfileViewModel
    {
        public bool IsTeacher { get; set; }
        public string FullName { get; set; }
        public string Username { get; set; }
        public string Email { get; set; }
        public string SchoolName { get; set; }
        public string ClassName { get; set; }
        public GradeLevel? Grade { get; set; }
        public IReadOnlyList<string> AssignedClasses { get; set; }
        public IReadOnlyList<string> AssignedSubjects { get; set; }

        public bool HasLocalPassword { get; set; }
        public bool IsGoogleLinked { get; set; }
        public string LinkedGoogleEmail { get; set; }

        public bool HasAvatar { get; set; }
        public string AvatarVersion { get; set; }
        public string AvatarInitials { get; set; }
    }

    public sealed class AvatarFileResult
    {
        public byte[] Content { get; set; }
        public string ContentType { get; set; }
    }

    public class ForgotPasswordViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập địa chỉ email Google đã liên kết.")]
        [EmailAddress(ErrorMessage = "Địa chỉ email không đúng định dạng.")]
        [StringLength(255)]
        public string Email { get; set; }
    }

    public class VerifyResetCodeViewModel
    {
        [Required(ErrorMessage = "Vui lòng nhập địa chỉ email Google đã liên kết.")]
        [EmailAddress(ErrorMessage = "Địa chỉ email không đúng định dạng.")]
        [StringLength(255)]
        public string Email { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập mã xác minh gồm 6 chữ số.")]
        [StringLength(12, MinimumLength = 6, ErrorMessage = "Mã xác minh gồm 6 chữ số.")]
        public string VerificationCode { get; set; }
    }

    public class ResetPasswordViewModel
    {
        public string Username { get; set; }
        public string VerifiedEmail { get; set; }
        public string FlowBinding { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng nhập mật khẩu mới.")]
        [StringLength(100, MinimumLength = 8, ErrorMessage = "Mật khẩu mới phải có ít nhất 8 ký tự.")]
        [DataType(DataType.Password)]
        public string NewPassword { get; set; }

        [System.Web.Mvc.AllowHtml]
        [Required(ErrorMessage = "Vui lòng xác nhận mật khẩu mới.")]
        [Compare("NewPassword", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; }
    }

    public class PasswordResetEmailViewModel
    {
        public string FullName { get; set; }
        public string Username { get; set; }
        public string VerifiedEmail { get; set; }
        public string VerificationCode { get; set; }
        public int ExpiryMinutes { get; set; }
        public string RequestedAtDisplay { get; set; }
    }
}