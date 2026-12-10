using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;

namespace itexam_v2.Models.Admin
{
    public class AdminManageIndexViewModel
    {
        public bool IsSuperAdmin { get; set; }
        public int? ManagedSchoolId { get; set; }
        public string ManagedSchoolName { get; set; }
        public string CurrentSchoolYear { get; set; }

        public List<AdminSchoolItemViewModel> Schools { get; set; } = new List<AdminSchoolItemViewModel>();
        public List<AdminSubjectOption> Subjects { get; set; } = new List<AdminSubjectOption>();
    }

    public class AdminSubjectOption
    {
        public int Id { get; set; }
        public string SubjectCode { get; set; }
        public string SubjectName { get; set; }
    }

    public class AdminSubjectCreateInputModel
    {
        [Required(ErrorMessage = "Vui lòng nhập mã môn học.")]
        [StringLength(30, ErrorMessage = "Mã môn học tối đa 30 ký tự.")]
        public string SubjectCode { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên môn học.")]
        [StringLength(150, ErrorMessage = "Tên môn học tối đa 150 ký tự.")]
        public string SubjectName { get; set; }
    }

    // =========================================================================
    // 1. QUẢN LÝ TRƯỜNG HỌC
    // =========================================================================
    public class AdminSchoolItemViewModel
    {
        public int Id { get; set; }
        public string SchoolCode { get; set; }
        public string SchoolName { get; set; }
        public string Address { get; set; }
        public bool IsActive { get; set; }
        public int ClassCount { get; set; }
        public int TeacherCount { get; set; }
        public int StudentCount { get; set; }
    }

    public class AdminSchoolUpsertInputModel
    {
        public int? Id { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập mã trường.")]
        [StringLength(50, ErrorMessage = "Mã trường tối đa 50 ký tự.")]
        public string SchoolCode { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên trường.")]
        [StringLength(200, ErrorMessage = "Tên trường tối đa 200 ký tự.")]
        public string SchoolName { get; set; }

        [StringLength(300, ErrorMessage = "Địa chỉ tối đa 300 ký tự.")]
        public string Address { get; set; }
    }

    // =========================================================================
    // 2. QUẢN LÝ LỚP HỌC
    // =========================================================================
    public class AdminClassItemViewModel
    {
        public int Id { get; set; }
        public int SchoolId { get; set; }
        public string SchoolName { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public bool IsActive { get; set; }
        public int StudentCount { get; set; }
        public List<string> AssignedTeachers { get; set; } = new List<string>();
        public int MaxStudents { get; set; }
    }

    public class AdminClassUpsertInputModel
    {
        public int? Id { get; set; }
        public int? SchoolId { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên lớp (VD: 6A1).")]
        [StringLength(50, ErrorMessage = "Tên lớp tối đa 50 ký tự.")]
        public string ClassName { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn Khối lớp.")]
        public GradeLevel Grade { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập năm học (VD: 2026-2027).")]
        [StringLength(20, ErrorMessage = "Năm học tối đa 20 ký tự.")]
        public string SchoolYear { get; set; }

        [Range(1, int.MaxValue, ErrorMessage = "Sĩ số tối đa phải từ 1 trở lên.")]
        public int MaxStudents { get; set; } = SchoolClass.DefaultMaxStudents;
    }

    // =========================================================================
    // 3. QUẢN LÝ TÀI KHOẢN (GIÁO VIÊN & HỌC SINH)
    // =========================================================================
    public class AdminUserFilterInputModel
    {
        public int? SchoolId { get; set; }
        public UserRole? Role { get; set; }
        public int? ClassId { get; set; }
        public bool? IsActive { get; set; }
        public string Keyword { get; set; }
    }

    public class AdminUserItemViewModel
    {
        public int Id { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public string Email { get; set; }
        public bool HasGoogleLink { get; set; }
        public string[] LinkedGoogleEmails { get; set; }
        public UserRole Role { get; set; }
        public string RoleName { get; set; }
        public int? SchoolId { get; set; }
        public string SchoolName { get; set; }
        public int? ClassId { get; set; }
        public string ClassName { get; set; }
        public int? SubjectId { get; set; }
        public string SubjectName { get; set; }
        public bool IsActive { get; set; }
        public bool IsPendingActivation { get; set; }
    }

    public class AdminUserUpsertInputModel
    {
        public int? Id { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập.")]
        [StringLength(100, ErrorMessage = "Tên đăng nhập tối đa 100 ký tự.")]
        public string Username { get; set; }

        [Required(ErrorMessage = "Vui lòng nhập họ và tên.")]
        [StringLength(150, ErrorMessage = "Họ và tên tối đa 150 ký tự.")]
        public string FullName { get; set; }

        [StringLength(150, ErrorMessage = "Email tối đa 150 ký tự.")]
        public string Email { get; set; }

        [Required(ErrorMessage = "Vui lòng chọn vai trò.")]
        public UserRole Role { get; set; }

        public int? SchoolId { get; set; }
        public int? ClassId { get; set; }
        public int? SubjectId { get; set; }

        /// <summary>
        /// Bắt buộc khi tạo mới tài khoản; có thể để trống khi chỉnh sửa.
        /// </summary>
        [StringLength(100, ErrorMessage = "Mật khẩu tối đa 100 ký tự.")]
        public string Password { get; set; }
    }

    // =========================================================================
    // 4. PHÂN CÔNG GIÁO VIÊN PHỤ TRÁCH LỚP
    // =========================================================================
    public class TeacherAssignmentMatrixViewModel
    {
        public int TeacherId { get; set; }
        public int SubjectId { get; set; }
        public string SchoolYear { get; set; }
        public List<TeacherAssignmentClassOption> Classes { get; set; } = new List<TeacherAssignmentClassOption>();
    }

    public class TeacherAssignmentClassOption
    {
        public int ClassId { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public bool IsAssigned { get; set; }
    }

    public class SaveTeacherAssignmentsInputModel
    {
        [Required]
        public int TeacherId { get; set; }

        [Required]
        public int SubjectId { get; set; }

        [Required]
        [StringLength(20)]
        public string SchoolYear { get; set; }

        public List<int> ClassIds { get; set; } = new List<int>();
    }
}