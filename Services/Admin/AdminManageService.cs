using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Admin;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Admin
{
    public interface IAdminManageService
    {
        Task<model_Result<AdminManageIndexViewModel>> GetIndexInitDataAsync(UserSessionModel currentUser);
        Task<model_Result<AdminSubjectOption>> CreateSubjectAsync(AdminSubjectCreateInputModel model, UserSessionModel currentUser);

        // 1. Trường học
        Task<model_Result<List<AdminSchoolItemViewModel>>> GetSchoolsAsync(UserSessionModel currentUser);
        Task<model_Result<int>> SaveSchoolAsync(AdminSchoolUpsertInputModel model, UserSessionModel currentUser);
        Task<model_Result<bool>> ToggleSchoolStatusAsync(int schoolId, UserSessionModel currentUser);

        // 2. Lớp học
        Task<model_Result<List<AdminClassItemViewModel>>> GetClassesAsync(int? schoolId, GradeLevel? grade, string schoolYear, UserSessionModel currentUser);
        Task<model_Result<int>> SaveClassAsync(AdminClassUpsertInputModel model, UserSessionModel currentUser);
        Task<model_Result<bool>> ToggleClassStatusAsync(int classId, UserSessionModel currentUser, bool lockOnly = false);
        Task<model_Result<bool>> DeleteClassAsync(int classId, UserSessionModel currentUser);

        // 3. Tài khoản
        Task<model_Result<List<AdminUserItemViewModel>>> GetUsersAsync(AdminUserFilterInputModel filter, UserSessionModel currentUser);
        Task<model_Result<int>> SaveUserAsync(AdminUserUpsertInputModel model, UserSessionModel currentUser);
        Task<model_Result<bool>> ToggleUserStatusAsync(int userId, UserSessionModel currentUser, bool lockOnly = false);
        Task<model_Result<bool>> DeleteUserAsync(int userId, UserSessionModel currentUser);
        Task<model_Result<bool>> ResetUserPasswordAsync(int userId, string newPassword, UserSessionModel currentUser);

        // 4. Phân công Giáo viên
        Task<model_Result<TeacherAssignmentMatrixViewModel>> GetTeacherAssignmentMatrixAsync(int teacherId, int subjectId, string schoolYear, UserSessionModel currentUser);
        Task<model_Result<int>> SaveTeacherAssignmentsAsync(SaveTeacherAssignmentsInputModel model, UserSessionModel currentUser);
    }

    public class AdminManageService : IAdminManageService
    {
        private readonly ItExamDbContext _db;
        private readonly IPracticeGradingGrantService _gradingGrants;

        public AdminManageService(ItExamDbContext db, IPracticeGradingGrantService gradingGrants = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _gradingGrants = gradingGrants ?? new PracticeGradingGrantService(_db);
        }

        /// <summary>
        /// Xác định SchoolId hiệu lực:
        /// - Nếu Admin đã gắn với 1 trường (SchoolId != null): BẮT BUỘC chỉ thao tác trên trường đó (bỏ qua requestedSchoolId từ client).
        /// - Nếu là SuperAdmin (SchoolId == null): cho phép chọn requestedSchoolId.
        /// </summary>
        private static int? ResolveManagedSchoolId(UserSessionModel currentUser, int? requestedSchoolId)
        {
            if (currentUser.SchoolId.HasValue && currentUser.SchoolId.Value > 0)
            {
                return currentUser.SchoolId.Value;
            }
            return requestedSchoolId;
        }

        internal static bool CanManageSchool(UserSessionModel currentUser, int? targetSchoolId)
        {
            if (currentUser == null || !currentUser.IsAdmin) return false;
            if (!currentUser.SchoolId.HasValue) return true; // SuperAdmin
            return currentUser.SchoolId.Value == targetSchoolId;
        }

        internal static bool CanDeleteUser(UserSessionModel currentUser, AppUser user)
        {
            return user != null && CanManageSchool(currentUser, user.SchoolId) && currentUser.UserId != user.Id &&
                (user.Role == UserRole.Student || user.Role == UserRole.Teacher);
        }

        internal static model_Result<bool> GetProtectedDeletionFailure(bool hasProtectedRecords, bool isActive, string reason)
        {
            return hasProtectedRecords ? model_Result<bool>.Fail(reason, isActive) : null;
        }

        internal static bool IsActiveAfterToggle(bool isActive, bool lockOnly)
        {
            return !lockOnly && !isActive;
        }

        internal static async Task<model_Result<bool>> GetUserDeletionHistoryFailureAsync(AppUser user,
            Func<Task<bool>> hasStudentHistory, Func<Task<bool>> hasTeachingHistory, Func<Task<bool>> hasAssignmentsMade)
        {
            if (await hasStudentHistory())
                return GetProtectedDeletionFailure(true, user.IsActive,
                    "Không thể xóa tài khoản vì đã có bài thi, bài thực hành hoặc tiến độ học.");
            if (await hasTeachingHistory())
                return GetProtectedDeletionFailure(true, user.IsActive,
                    "Không thể xóa tài khoản vì đã tạo học liệu hoặc chấm bài.");
            return GetProtectedDeletionFailure(await hasAssignmentsMade(), user.IsActive,
                "Không thể xóa tài khoản vì đã phân công giáo viên.");
        }

        public async Task<model_Result<AdminManageIndexViewModel>> GetIndexInitDataAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<AdminManageIndexViewModel>.Fail("Chức năng chỉ dành cho Quản trị viên.");
            }

            var schoolsResult = await GetSchoolsAsync(currentUser);
            var subjects = await _db.Subjects
                .AsNoTracking()
                .Where(s => s.IsActive)
                .OrderBy(s => s.Id)
                .Select(s => new AdminSubjectOption
                {
                    Id = s.Id,
                    SubjectCode = s.SubjectCode,
                    SubjectName = s.SubjectName
                })
                .ToListAsync();

            int year = DateTime.Now.Month >= 8 ? DateTime.Now.Year : DateTime.Now.Year - 1;
            string defaultSchoolYear = $"{year}-{year + 1}";

            var vm = new AdminManageIndexViewModel
            {
                IsSuperAdmin = !currentUser.SchoolId.HasValue,
                ManagedSchoolId = currentUser.SchoolId,
                ManagedSchoolName = currentUser.SchoolName ?? (currentUser.SchoolId.HasValue ? "Trường của bạn" : "Toàn hệ thống"),
                CurrentSchoolYear = defaultSchoolYear,
                Schools = schoolsResult.IsSuccess ? schoolsResult.Data : new List<AdminSchoolItemViewModel>(),
                Subjects = subjects
            };

            return model_Result<AdminManageIndexViewModel>.Success(vm);
        }

        internal static model_Result<Subject> PrepareNewSubject(AdminSubjectCreateInputModel model, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin || currentUser.SchoolId.HasValue)
                return model_Result<Subject>.Fail("Chỉ Quản trị viên hệ thống mới có quyền tạo môn học.");

            model = new AdminSubjectCreateInputModel
            {
                SubjectCode = AdminUserImport.SubjectKey(model?.SubjectCode),
                SubjectName = AdminUserImport.NormalizeSubjectText(model?.SubjectName)
            };
            var errors = new List<ValidationResult>();
            if (!Validator.TryValidateObject(model, new ValidationContext(model), errors, true))
                return model_Result<Subject>.Fail(errors[0].ErrorMessage);

            return model_Result<Subject>.Success(new Subject
            {
                SubjectCode = model.SubjectCode,
                SubjectName = model.SubjectName
            });
        }

        internal static bool HasSubjectConflict(IEnumerable<Subject> subjects, Subject subject)
        {
            string code = AdminUserImport.SubjectKey(subject.SubjectCode);
            string name = AdminUserImport.SubjectKey(subject.SubjectName);
            return subjects.Any(s => AdminUserImport.SubjectKey(s.SubjectCode) == code || AdminUserImport.SubjectKey(s.SubjectName) == name);
        }

        public async Task<model_Result<AdminSubjectOption>> CreateSubjectAsync(AdminSubjectCreateInputModel model, UserSessionModel currentUser)
        {
            var prepared = PrepareNewSubject(model, currentUser);
            if (!prepared.IsSuccess)
                return model_Result<AdminSubjectOption>.Fail(prepared.Message);

            var subject = prepared.Data;
            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var subjects = await _db.Subjects.AsNoTracking().ToListAsync();
                if (HasSubjectConflict(subjects, subject))
                    return model_Result<AdminSubjectOption>.Fail("Mã hoặc tên môn học đã tồn tại trong danh mục dùng chung.");

                _db.Subjects.Add(subject);
                try
                {
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (DbUpdateException)
                {
                    return model_Result<AdminSubjectOption>.Fail("Không thể tạo môn học. Vui lòng thử lại.");
                }
            }

            return model_Result<AdminSubjectOption>.Success(new AdminSubjectOption
            {
                Id = subject.Id,
                SubjectCode = subject.SubjectCode,
                SubjectName = subject.SubjectName
            }, "Đã tạo môn học mới.");
        }

        // =====================================================================
        // 1. QUẢN LÝ TRƯỜNG HỌC
        // =====================================================================
        public async Task<model_Result<List<AdminSchoolItemViewModel>>> GetSchoolsAsync(UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<List<AdminSchoolItemViewModel>>.Fail("Bạn không có quyền xem danh sách trường học.");
            }

            var query = _db.Schools.AsNoTracking().AsQueryable();
            if (currentUser.SchoolId.HasValue)
            {
                int mySchoolId = currentUser.SchoolId.Value;
                query = query.Where(s => s.Id == mySchoolId);
            }

            var list = await query
                .OrderBy(s => s.SchoolName)
                .Select(s => new AdminSchoolItemViewModel
                {
                    Id = s.Id,
                    SchoolCode = s.SchoolCode,
                    SchoolName = s.SchoolName,
                    Address = s.Address,
                    IsActive = s.IsActive,
                    ClassCount = _db.Classes.Count(c => c.SchoolId == s.Id),
                    TeacherCount = _db.Users.Count(u => u.SchoolId == s.Id && u.Role == UserRole.Teacher),
                    StudentCount = _db.Users.Count(u => u.SchoolId == s.Id && u.Role == UserRole.Student)
                })
                .ToListAsync();

            return model_Result<List<AdminSchoolItemViewModel>>.Success(list);
        }

        public async Task<model_Result<int>> SaveSchoolAsync(AdminSchoolUpsertInputModel model, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền cập nhật thông tin trường học.");
            }

            string code = model.SchoolCode.Trim().ToUpperInvariant();
            string name = model.SchoolName.Trim();
            string address = string.IsNullOrWhiteSpace(model.Address) ? null : model.Address.Trim();

            if (model.Id.HasValue && model.Id.Value > 0)
            {
                int editId = model.Id.Value;
                if (!CanManageSchool(currentUser, editId))
                {
                    return model_Result<int>.Fail("Bạn chỉ được phép chỉnh sửa thông tin trường học của mình.");
                }

                var school = await _db.Schools.FirstOrDefaultAsync(s => s.Id == editId);
                if (school == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy trường học.");
                }

                bool duplicateCode = await _db.Schools.AnyAsync(s => s.SchoolCode == code && s.Id != editId);
                if (duplicateCode)
                {
                    return model_Result<int>.Fail($"Mã trường \"{code}\" đã tồn tại.");
                }

                school.SchoolCode = code;
                school.SchoolName = name;
                school.Address = address;

                await _db.SaveChangesAsync();
                return model_Result<int>.Success(school.Id, "Cập nhật thông tin trường học thành công!");
            }

            // Tạo trường mới: chỉ cho phép Admin hệ thống (SchoolId == null)
            if (currentUser.SchoolId.HasValue)
            {
                return model_Result<int>.Fail("Tài khoản Admin trường không có quyền tạo thêm trường học mới.");
            }

            bool existsCode = await _db.Schools.AnyAsync(s => s.SchoolCode == code);
            if (existsCode)
            {
                return model_Result<int>.Fail($"Mã trường \"{code}\" đã tồn tại.");
            }

            var newSchool = new School
            {
                SchoolCode = code,
                SchoolName = name,
                Address = address,
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            _db.Schools.Add(newSchool);
            await _db.SaveChangesAsync();
            return model_Result<int>.Success(newSchool.Id, "Đã thêm trường học mới thành công!");
        }

        public async Task<model_Result<bool>> ToggleSchoolStatusAsync(int schoolId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin || currentUser.SchoolId.HasValue)
            {
                return model_Result<bool>.Fail("Chỉ Quản trị viên hệ thống mới có quyền khóa/mở khóa trường học.");
            }

            var school = await _db.Schools.FirstOrDefaultAsync(s => s.Id == schoolId);
            if (school == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy trường học.");
            }

            school.IsActive = !school.IsActive;
            await _db.SaveChangesAsync();

            if (!school.IsActive)
            {
                await _gradingGrants.RevokeForSchoolAsync(schoolId, "school_deactivated");
            }

            string msg = school.IsActive
                ? $"Đã mở hoạt động trường {school.SchoolName}."
                : $"Đã tạm khóa trường {school.SchoolName}.";
            return model_Result<bool>.Success(school.IsActive, msg);
        }

        // =====================================================================
        // 2. QUẢN LÝ LỚP HỌC
        // =====================================================================
        public async Task<model_Result<List<AdminClassItemViewModel>>> GetClassesAsync(
            int? schoolId,
            GradeLevel? grade,
            string schoolYear,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<List<AdminClassItemViewModel>>.Fail("Bạn không có quyền xem danh sách lớp học.");
            }

            int? targetSchoolId = ResolveManagedSchoolId(currentUser, schoolId);

            var query = _db.Classes.AsNoTracking().AsQueryable();
            if (targetSchoolId.HasValue && targetSchoolId.Value > 0)
            {
                int sid = targetSchoolId.Value;
                query = query.Where(c => c.SchoolId == sid);
            }

            if (grade.HasValue)
            {
                GradeLevel g = grade.Value;
                query = query.Where(c => c.Grade == g);
            }

            if (!string.IsNullOrWhiteSpace(schoolYear))
            {
                string sy = schoolYear.Trim();
                query = query.Where(c => c.SchoolYear == sy);
            }

            var rawClasses = await query
                .OrderBy(c => c.Grade)
                .ThenBy(c => c.ClassName)
                .Select(c => new
                {
                    c.Id,
                    c.SchoolId,
                    SchoolName = c.School != null ? c.School.SchoolName : "",
                    c.ClassName,
                    c.Grade,
                    c.SchoolYear,
                    c.IsActive,
                    c.MaxStudents,
                    StudentCount = _db.Users.Count(u => u.ClassId == c.Id && u.Role == UserRole.Student && u.IsActive)
                })
                .ToListAsync();

            var classIds = rawClasses.Select(c => c.Id).ToList();
            var assignments = await _db.TeacherClassAssignments
                .AsNoTracking()
                .Where(a => classIds.Contains(a.ClassId) && a.IsActive)
                .Select(a => new
                {
                    a.ClassId,
                    TeacherName = a.Teacher.FullName,
                    SubjectName = a.Subject.SubjectName
                })
                .ToListAsync();

            var assignLookup = assignments
                .GroupBy(a => a.ClassId)
                .ToDictionary(g => g.Key, g => g.Select(x => $"{x.TeacherName} ({x.SubjectName})").Distinct().ToList());

            var result = rawClasses.Select(c => new AdminClassItemViewModel
            {
                Id = c.Id,
                SchoolId = c.SchoolId,
                SchoolName = c.SchoolName,
                ClassName = c.ClassName,
                Grade = c.Grade,
                SchoolYear = c.SchoolYear,
                IsActive = c.IsActive,
                StudentCount = c.StudentCount,
                MaxStudents = c.MaxStudents,
                AssignedTeachers = assignLookup.TryGetValue(c.Id, out var list) ? list : new List<string>()
            }).ToList();

            return model_Result<List<AdminClassItemViewModel>>.Success(result);
        }

        public async Task<model_Result<int>> SaveClassAsync(AdminClassUpsertInputModel model, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền quản lý lớp học.");
            }

            if (ContainsClassNameSlash(model?.ClassName))
            {
                return model_Result<int>.Fail("Tên lớp không được chứa ký tự '/'. Đề xuất đổi sang '-'");
            }

            if (model.MaxStudents < 1)
            {
                return model_Result<int>.Fail("Sĩ số tối đa phải từ 1 trở lên.");
            }

            int? targetSchoolId = ResolveManagedSchoolId(currentUser, model.SchoolId);
            if (!targetSchoolId.HasValue || targetSchoolId.Value <= 0)
            {
                return model_Result<int>.Fail("Vui lòng chọn Trường học cho lớp.");
            }

            string className = model.ClassName.Trim();
            string schoolYear = model.SchoolYear.Trim();

            if (model.Id.HasValue && model.Id.Value > 0)
            {
                int editId = model.Id.Value;
                var cls = await _db.Classes.FirstOrDefaultAsync(c => c.Id == editId);
                if (cls == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy lớp học cần cập nhật.");
                }

                if (!CanManageSchool(currentUser, cls.SchoolId))
                {
                    return model_Result<int>.Fail("Bạn không có quyền chỉnh sửa lớp học của trường khác.");
                }

                bool duplicate = await _db.Classes.AnyAsync(c =>
                    c.SchoolId == cls.SchoolId &&
                    c.ClassName == className &&
                    c.SchoolYear == schoolYear &&
                    c.Id != editId);

                if (duplicate)
                {
                    return model_Result<int>.Fail($"Lớp {className} (năm học {schoolYear}) đã tồn tại trong trường.");
                }

                cls.ClassName = className;
                cls.Grade = model.Grade;
                cls.SchoolYear = schoolYear;
                cls.MaxStudents = model.MaxStudents;

                await _db.SaveChangesAsync();
                return model_Result<int>.Success(cls.Id, "Cập nhật lớp học thành công!");
            }

            bool exists = await _db.Classes.AnyAsync(c =>
                c.SchoolId == targetSchoolId.Value &&
                c.ClassName == className &&
                c.SchoolYear == schoolYear);

            if (exists)
            {
                return model_Result<int>.Fail($"Lớp {className} (năm học {schoolYear}) đã tồn tại trong trường.");
            }

            var newClass = new SchoolClass
            {
                SchoolId = targetSchoolId.Value,
                ClassName = className,
                Grade = model.Grade,
                SchoolYear = schoolYear,
                MaxStudents = model.MaxStudents,
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            _db.Classes.Add(newClass);
            await _db.SaveChangesAsync();
            return model_Result<int>.Success(newClass.Id, $"Đã tạo lớp {className} thành công!");
        }

        internal static bool ContainsClassNameSlash(string className)
        {
            return className != null && className.IndexOf('/') >= 0;
        }

        public async Task<model_Result<bool>> ToggleClassStatusAsync(int classId, UserSessionModel currentUser, bool lockOnly = false)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<bool>.Fail("Bạn không có quyền thay đổi trạng thái lớp học.");
            }

            var cls = await _db.Classes.FirstOrDefaultAsync(c => c.Id == classId);
            if (cls == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy lớp học.");
            }

            if (!CanManageSchool(currentUser, cls.SchoolId))
            {
                return model_Result<bool>.Fail("Bạn không có quyền thao tác trên lớp học của trường khác.");
            }

            cls.IsActive = IsActiveAfterToggle(cls.IsActive, lockOnly);
            await _db.SaveChangesAsync();

            if (!cls.IsActive)
            {
                await _gradingGrants.RevokeForClassAsync(classId, "class_deactivated");
            }

            string msg = cls.IsActive
                ? $"Đã mở lại lớp {cls.ClassName}."
                : $"Đã khóa lớp {cls.ClassName}.";
            return model_Result<bool>.Success(cls.IsActive, msg);
        }

        public async Task<model_Result<bool>> DeleteClassAsync(int classId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
                return model_Result<bool>.Fail("Bạn không có quyền xóa lớp học.");

            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var cls = await _db.Classes.FirstOrDefaultAsync(c => c.Id == classId);
                if (cls == null || !CanManageSchool(currentUser, cls.SchoolId))
                    return model_Result<bool>.Fail("Không tìm thấy lớp học hoặc bạn không có quyền xóa lớp này.");

                var protectedFailure = GetProtectedDeletionFailure(await _db.Users.AnyAsync(u => u.ClassId == classId),
                    cls.IsActive, "Không thể xóa lớp vì vẫn còn học sinh gắn với lớp.");
                if (protectedFailure != null)
                    return protectedFailure;

                var assignments = await _db.TeacherClassAssignments.Where(a => a.ClassId == classId).ToListAsync();
                _db.TeacherClassAssignments.RemoveRange(assignments);
                _db.Classes.Remove(cls);
                try
                {
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (DbUpdateException)
                {
                    return model_Result<bool>.Fail("Không thể xóa lớp. Vui lòng tải lại danh sách và thử lại.");
                }

                await _gradingGrants.RevokeForClassAsync(classId, "class_deleted");
                return model_Result<bool>.Success(true, $"Đã xóa vĩnh viễn lớp {cls.ClassName}.");
            }
        }

        // =====================================================================
        // 3. QUẢN LÝ TÀI KHOẢN (GIÁO VIÊN & HỌC SINH)
        // =====================================================================
        public async Task<model_Result<List<AdminUserItemViewModel>>> GetUsersAsync(
            AdminUserFilterInputModel filter,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<List<AdminUserItemViewModel>>.Fail("Bạn không có quyền xem danh sách tài khoản.");
            }

            int? targetSchoolId = ResolveManagedSchoolId(currentUser, filter?.SchoolId);
            var query = _db.Users.AsNoTracking().AsQueryable();

            if (targetSchoolId.HasValue && targetSchoolId.Value > 0)
            {
                int sid = targetSchoolId.Value;
                query = query.Where(u => u.SchoolId == sid);
            }

            // Admin trường không quản lý tài khoản SuperAdmin (SchoolId == null)
            if (currentUser.SchoolId.HasValue)
            {
                query = query.Where(u => u.Role != UserRole.Admin || u.Id == currentUser.UserId);
            }

            if (filter != null)
            {
                if (filter.Role.HasValue)
                {
                    UserRole r = filter.Role.Value;
                    query = query.Where(u => u.Role == r);
                }

                if (filter.ClassId.HasValue && filter.ClassId.Value > 0)
                {
                    int cid = filter.ClassId.Value;
                    query = query.Where(u => u.ClassId == cid);
                }

                if (filter.IsActive.HasValue)
                {
                    bool act = filter.IsActive.Value;
                    query = query.Where(u => u.IsActive == act);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(u => u.Username.Contains(kw) || u.FullName.Contains(kw) || (u.Email != null && u.Email.Contains(kw)));
                }
            }

            var rawUsers = await query
                .OrderBy(u => u.Role)
                .ThenBy(u => u.FullName)
                .Take(300)
                .Select(u => new
                {
                    u.Id,
                    u.Username,
                    u.FullName,
                    u.Email,
                    LinkedGoogleEmails = u.UserLogins
                        .Where(l => l.Provider == AuthProviderType.Google)
                        .OrderBy(l => l.Id)
                        .Select(l => l.ProviderEmail),
                    u.Role,
                    u.SchoolId,
                    SchoolName = u.School != null ? u.School.SchoolName : "",
                    u.ClassId,
                    ClassName = u.SchoolClass != null ? u.SchoolClass.ClassName : "",
                    u.SubjectId,
                    SubjectName = u.Subject != null ? u.Subject.SubjectName : "",
                    u.IsActive,
                    IsPendingActivation = u.ActivationCodeHash != null
                })
                .ToListAsync();

            var items = rawUsers.Select(u => new AdminUserItemViewModel
            {
                Id = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Email = u.Email,
                HasGoogleLink = u.LinkedGoogleEmails.Any(),
                LinkedGoogleEmails = NormalizeLinkedGoogleEmails(u.LinkedGoogleEmails),
                Role = u.Role,
                RoleName = u.Role == UserRole.Admin ? "Quản trị viên" : (u.Role == UserRole.Teacher ? "Giáo viên" : "Học sinh"),
                SchoolId = u.SchoolId,
                SchoolName = u.SchoolName,
                ClassId = u.ClassId,
                ClassName = u.ClassName,
                SubjectId = u.SubjectId,
                SubjectName = u.SubjectName,
                IsActive = u.IsActive,
                IsPendingActivation = u.IsPendingActivation
            }).ToList();

            return model_Result<List<AdminUserItemViewModel>>.Success(items);
        }

        internal static string[] NormalizeLinkedGoogleEmails(IEnumerable<string> providerEmails)
        {
            return providerEmails.Where(email => !string.IsNullOrWhiteSpace(email))
                .Select(email => email.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public async Task<model_Result<int>> SaveUserAsync(AdminUserUpsertInputModel model, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền quản lý tài khoản.");
            }

            int? targetSchoolId = ResolveManagedSchoolId(currentUser, model.SchoolId);

            // Admin trường chỉ được tạo/sửa Giáo viên và Học sinh trong trường mình
            if (currentUser.SchoolId.HasValue && model.Role == UserRole.Admin)
            {
                return model_Result<int>.Fail("Admin trường không có quyền tạo hoặc cấp quyền Quản trị viên.");
            }

            if (model.Role != UserRole.Admin && (!targetSchoolId.HasValue || targetSchoolId.Value <= 0))
            {
                return model_Result<int>.Fail("Vui lòng chọn Trường học cho tài khoản.");
            }

            // Kiểm tra lớp học thuộc đúng trường nếu là Học sinh
            int? validClassId = null;
            if (model.Role == UserRole.Student && model.ClassId.HasValue && model.ClassId.Value > 0)
            {
                bool classValid = await _db.Classes.AnyAsync(c => c.Id == model.ClassId.Value && c.SchoolId == targetSchoolId.Value);
                if (!classValid)
                {
                    return model_Result<int>.Fail("Lớp học được chọn không thuộc trường học này.");
                }
                validClassId = model.ClassId.Value;
            }

            int? validSubjectId = (model.Role == UserRole.Teacher)
                ? (model.SubjectId.HasValue && model.SubjectId.Value > 0 ? model.SubjectId.Value : 1)
                : (int?)null;

            string username = model.Username.Trim();
            string fullName = model.FullName.Trim();
            string email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim();

            if (model.Id.HasValue && model.Id.Value > 0)
            using (var transaction = _db.Database.BeginTransaction())
            {
                int editId = model.Id.Value;
                var user = await _db.Users.SqlQuery(
                    "SELECT * FROM dbo.Users WITH (UPDLOCK, ROWLOCK) WHERE Id = @p0", editId).SingleOrDefaultAsync();
                if (user == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy tài khoản cần cập nhật.");
                }

                if (currentUser.SchoolId.HasValue && user.SchoolId != currentUser.SchoolId.Value)
                {
                    return model_Result<int>.Fail("Bạn không có quyền chỉnh sửa tài khoản của trường khác.");
                }

                bool duplicateUser = await _db.Users.AnyAsync(u => u.Username == username && u.Id != editId);
                if (duplicateUser)
                {
                    return model_Result<int>.Fail($"Tên đăng nhập \"{username}\" đã tồn tại.");
                }

                bool hasGoogleLink = await _db.UserLogins.AnyAsync(l => l.UserId == editId && l.Provider == AuthProviderType.Google);
                email = EditableAccountEmail(email, hasGoogleLink);
                string editEmailError = email == user.Email ? null : await CheckEmailAsync(email, editId, currentUser);
                if (editEmailError != null)
                {
                    return model_Result<int>.Fail(editEmailError);
                }

                UserRole previousRole = user.Role;
                int? previousSchoolId = user.SchoolId;
                int? previousSubjectId = user.SubjectId;
                bool roleChanged = user.Role != model.Role;
                int? previousClassId = user.ClassId;
                bool classChanged = user.ClassId != validClassId;
                bool schoolChanged = previousSchoolId != targetSchoolId;
                bool subjectChanged = previousSubjectId != validSubjectId;
                user.Username = username;
                user.FullName = fullName;
                if (email != null) user.Email = email;
                user.Role = model.Role;
                user.SchoolId = targetSchoolId;
                user.ClassId = validClassId;
                user.SubjectId = validSubjectId;
                user.UpdatedAt = DateTime.Now;

                if (!string.IsNullOrWhiteSpace(model.Password))
                {
                    user.PasswordHash = PasswordHasherHelper.HashPassword(model.Password.Trim());
                    user.ActivationCodeHash = null;
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                }
                else if (roleChanged || classChanged || schoolChanged || subjectChanged)
                {
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                }

                if (user.Role == UserRole.Student && classChanged)
                {
                    SchoolClass newCls = validClassId.HasValue
                        ? await _db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == validClassId.Value)
                        : null;
                    await SchoolYearRolloverService.SyncManualClassChangeAsync(
                        _db, user, previousClassId, newCls, currentUser.UserId, DateTime.Now);
                }

                await _db.SaveChangesAsync();
                transaction.Commit();

                if ((previousRole == UserRole.Teacher || user.Role == UserRole.Teacher) &&
                    (roleChanged || schoolChanged || subjectChanged))
                {
                    await _gradingGrants.RevokeForTeacherAsync(user.Id, "teacher_scope_changed");
                }

                if ((previousRole == UserRole.Student || user.Role == UserRole.Student) &&
                    (roleChanged || schoolChanged || classChanged))
                {
                    await _gradingGrants.RevokeForStudentAsync(user.Id, "student_scope_changed");
                }

                return model_Result<int>.Success(user.Id, "Cập nhật tài khoản thành công!");
            }

            if (string.IsNullOrWhiteSpace(model.Password) || model.Password.Trim().Length < 6)
            {
                return model_Result<int>.Fail("Vui lòng nhập mật khẩu tối thiểu 6 ký tự khi tạo tài khoản mới.");
            }

            bool existsUser = await _db.Users.AnyAsync(u => u.Username == username);
            if (existsUser)
            {
                return model_Result<int>.Fail($"Tên đăng nhập \"{username}\" đã tồn tại.");
            }

            string newEmailError = await CheckEmailAsync(email, 0, currentUser);
            if (newEmailError != null)
            {
                return model_Result<int>.Fail(newEmailError);
            }

            if (email == null)
            {
                email = await GenerateUnusedEmailAsync(model.Role);
                if (email == null)
                {
                    return model_Result<int>.Fail("Không tạo được email tự động, vui lòng thử lại hoặc nhập email.");
                }
            }

            var newUser = new AppUser
            {
                Username = username,
                PasswordHash = PasswordHasherHelper.HashPassword(model.Password.Trim()),
                FullName = fullName,
                Email = email,
                Role = model.Role,
                SchoolId = targetSchoolId,
                ClassId = validClassId,
                SubjectId = validSubjectId,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            _db.Users.Add(newUser);
            await _db.SaveChangesAsync();

            if (newUser.Role == UserRole.Student && validClassId.HasValue)
            {
                var assignedCls = await _db.Classes.AsNoTracking().FirstOrDefaultAsync(c => c.Id == validClassId.Value);
                if (assignedCls != null)
                {
                    await SchoolYearRolloverService.SyncManualClassChangeAsync(
                        _db, newUser, null, assignedCls, currentUser.UserId, DateTime.Now);
                    await _db.SaveChangesAsync();
                }
            }

            return model_Result<int>.Success(newUser.Id, $"Đã tạo tài khoản \"{username}\" thành công!");
        }

        internal static string EditableAccountEmail(string email, bool hasGoogleLink) => hasGoogleLink ? null : email;

        public const string UnusableEmailMessage = "Email không hợp lệ hoặc không dùng được, vui lòng nhập email khác.";

        public static string EmailConflictMessage(string email, int? conflictingSchoolId, UserSessionModel currentUser)
        {
            bool conflictInScope = !currentUser.SchoolId.HasValue || conflictingSchoolId == currentUser.SchoolId;
            return conflictInScope ? $"Email \"{email}\" đã được dùng cho tài khoản khác." : UnusableEmailMessage;
        }

        private async Task<string> CheckEmailAsync(string email, int excludeUserId, UserSessionModel currentUser)
        {
            if (email == null) return null;
            if (email.IndexOf('@') <= 0) return UnusableEmailMessage;

            var conflict = await _db.Users
                .Where(u => u.Email == email && u.Id != excludeUserId)
                .Select(u => new { u.SchoolId })
                .FirstOrDefaultAsync();
            return conflict == null ? null : EmailConflictMessage(email, conflict.SchoolId, currentUser);
        }

        private async Task<string> GenerateUnusedEmailAsync(UserRole role)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                string candidate = AdminUserImport.GenerateEmail(role);
                if (!await _db.Users.AnyAsync(u => u.Email == candidate)) return candidate;
            }
            return null;
        }

        public async Task<model_Result<bool>> ToggleUserStatusAsync(int userId, UserSessionModel currentUser, bool lockOnly = false)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<bool>.Fail("Bạn không có quyền khóa/mở khóa tài khoản.");
            }

            if (userId == currentUser.UserId)
            {
                return model_Result<bool>.Fail("Bạn không thể tự khóa tài khoản đang đăng nhập.");
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy tài khoản.");
            }

            if (currentUser.SchoolId.HasValue && (user.SchoolId != currentUser.SchoolId.Value || user.Role == UserRole.Admin))
            {
                return model_Result<bool>.Fail("Bạn không có quyền thao tác trên tài khoản này.");
            }

            user.IsActive = IsActiveAfterToggle(user.IsActive, lockOnly);
            user.SecurityStamp = Guid.NewGuid().ToString("N"); // Đá văng phiên cũ ngay lập tức
            user.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            if (!user.IsActive)
            {
                if (user.Role == UserRole.Teacher)
                {
                    await _gradingGrants.RevokeForTeacherAsync(user.Id, "teacher_deactivated");
                }
                else if (user.Role == UserRole.Student)
                {
                    await _gradingGrants.RevokeForStudentAsync(user.Id, "student_deactivated");
                }
            }

            string msg = user.IsActive
                ? $"Đã mở khóa tài khoản {user.Username}."
                : $"Đã khóa tài khoản {user.Username}.";
            return model_Result<bool>.Success(user.IsActive, msg);
        }

        public async Task<model_Result<bool>> DeleteUserAsync(int userId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin || userId == currentUser.UserId)
                return model_Result<bool>.Fail("Bạn không có quyền xóa tài khoản này.");

            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
                if (!CanDeleteUser(currentUser, user))
                    return model_Result<bool>.Fail("Không tìm thấy tài khoản hoặc bạn không có quyền xóa tài khoản này.");

                var protectedFailure = await GetUserDeletionHistoryFailureAsync(user,
                    async () => await _db.ExamAttempts.AnyAsync(a => a.StudentId == userId) ||
                        await _db.StudentPractices.AnyAsync(p => p.StudentId == userId) ||
                        await _db.StudentLessons.AnyAsync(l => l.StudentId == userId),
                    async () => await _db.Questions.AnyAsync(q => q.CreatedByUserId == userId) ||
                        await _db.Exams.AnyAsync(e => e.CreatedByUserId == userId) ||
                        await _db.Lessons.AnyAsync(l => l.CreatedByUserId == userId) ||
                        await _db.PracticeTopics.AnyAsync(t => t.CreatedByUserId == userId) ||
                        await _db.StudentPractices.AnyAsync(p => p.GradedByUserId == userId),
                    () => _db.TeacherClassAssignments.AnyAsync(a => a.AssignedByUserId == userId && a.TeacherId != userId));
                if (protectedFailure != null)
                    return protectedFailure;

                string deletedAvatarKey = user.AvatarKey;
                var logins = await _db.UserLogins.Where(l => l.UserId == userId).ToListAsync();
                var resetTokens = await _db.PasswordResetTokens.Where(t => t.UserId == userId).ToListAsync();
                var wrongProgress = await _db.StudentWrongQuestionProgresses.Where(w => w.StudentId == userId).ToListAsync();
                var lessonNotes = await _db.StudentLessonNotes.Where(n => n.StudentId == userId).ToListAsync();
                var assignments = await _db.TeacherClassAssignments.Where(a => a.TeacherId == userId).ToListAsync();
                var reportedIssues = await _db.QuestionIssueReports.Where(r => r.ReporterStudentId == userId).ToListAsync();
                var resolvedIssues = await _db.QuestionIssueReports.Where(r => r.ResolvedByTeacherId == userId).ToListAsync();
                foreach (var issue in resolvedIssues)
                {
                    issue.ResolvedByTeacherId = null;
                }
                _db.UserLogins.RemoveRange(logins);
                _db.PasswordResetTokens.RemoveRange(resetTokens);
                _db.StudentWrongQuestionProgresses.RemoveRange(wrongProgress);
                _db.StudentLessonNotes.RemoveRange(lessonNotes);
                _db.TeacherClassAssignments.RemoveRange(assignments);
                _db.QuestionIssueReports.RemoveRange(reportedIssues);
                _db.Users.Remove(user);
                try
                {
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (DbUpdateException)
                {
                    return model_Result<bool>.Fail("Không thể xóa tài khoản. Vui lòng tải lại danh sách và thử lại.");
                }

                if (!string.IsNullOrWhiteSpace(deletedAvatarKey))
                {
                    await CleanupDeletedUserAvatarAsync(deletedAvatarKey, () => R2UploadService.Instance);
                }

                if (user.Role == UserRole.Teacher)
                {
                    await _gradingGrants.RevokeForTeacherAsync(user.Id, "teacher_deleted");
                }
                else if (user.Role == UserRole.Student)
                {
                    await _gradingGrants.RevokeForStudentAsync(user.Id, "student_deleted");
                }

                return model_Result<bool>.Success(true, $"Đã xóa vĩnh viễn tài khoản {user.Username}.");
            }
        }

        public static async Task CleanupDeletedUserAvatarAsync(string avatarKey, Func<IR2StorageService> r2StorageFactory)
        {
            if (string.IsNullOrWhiteSpace(avatarKey) || r2StorageFactory == null)
            {
                return;
            }

            try
            {
                IR2StorageService r2Storage = r2StorageFactory();
                if (r2Storage != null)
                {
                    await r2Storage.DeleteFilesAsync(new List<string> { avatarKey });
                }
            }
            catch
            {
                // Best-effort cleanup after DB commit so missing R2 config or storage hiccups never fail account deletion.
            }
        }

        public async Task<model_Result<bool>> ResetUserPasswordAsync(int userId, string newPassword, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<bool>.Fail("Bạn không có quyền đặt lại mật khẩu.");
            }

            if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Trim().Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có tối thiểu 6 ký tự.");
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy tài khoản.");
            }

            if (currentUser.SchoolId.HasValue && (user.SchoolId != currentUser.SchoolId.Value || user.Role == UserRole.Admin))
            {
                return model_Result<bool>.Fail("Bạn không có quyền đặt lại mật khẩu cho tài khoản này.");
            }

            user.PasswordHash = PasswordHasherHelper.HashPassword(newPassword.Trim());
            user.ActivationCodeHash = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            return model_Result<bool>.Success(true, $"Đã đặt lại mật khẩu cho tài khoản {user.Username}.");
        }

        // =====================================================================
        // 4. PHÂN CÔNG GIÁO VIÊN PHỤ TRÁCH LỚP
        // =====================================================================
        public async Task<model_Result<TeacherAssignmentMatrixViewModel>> GetTeacherAssignmentMatrixAsync(
            int teacherId,
            int subjectId,
            string schoolYear,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<TeacherAssignmentMatrixViewModel>.Fail("Bạn không có quyền xem phân công giảng dạy.");
            }

            var teacher = await _db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == teacherId && u.Role == UserRole.Teacher && u.IsActive);

            if (teacher == null || !teacher.SchoolId.HasValue)
            {
                return model_Result<TeacherAssignmentMatrixViewModel>.Fail("Không tìm thấy giáo viên hợp lệ.");
            }

            if (!CanManageSchool(currentUser, teacher.SchoolId.Value))
            {
                return model_Result<TeacherAssignmentMatrixViewModel>.Fail("Bạn không có quyền phân công giáo viên của trường khác.");
            }

            int targetSubjectId = subjectId > 0 ? subjectId : (teacher.SubjectId ?? 1);
            string targetYear = string.IsNullOrWhiteSpace(schoolYear) ? "" : schoolYear.Trim();

            var classQuery = _db.Classes
                .AsNoTracking()
                .Where(c => c.SchoolId == teacher.SchoolId.Value && c.IsActive);

            if (!string.IsNullOrEmpty(targetYear))
            {
                classQuery = classQuery.Where(c => c.SchoolYear == targetYear);
            }

            var schoolClasses = await classQuery
                .OrderBy(c => c.Grade)
                .ThenBy(c => c.ClassName)
                .Select(c => new { c.Id, c.ClassName, c.Grade })
                .ToListAsync();

            var assignedClassIds = await _db.TeacherClassAssignments
                .AsNoTracking()
                .Where(a => a.TeacherId == teacherId
                            && a.SubjectId == targetSubjectId
                            && a.SchoolYear == targetYear
                            && a.IsActive)
                .Select(a => a.ClassId)
                .ToListAsync();

            var assignedSet = new HashSet<int>(assignedClassIds);

            var vm = new TeacherAssignmentMatrixViewModel
            {
                TeacherId = teacherId,
                SubjectId = targetSubjectId,
                SchoolYear = targetYear,
                Classes = schoolClasses.Select(c => new TeacherAssignmentClassOption
                {
                    ClassId = c.Id,
                    ClassName = c.ClassName,
                    Grade = c.Grade,
                    IsAssigned = assignedSet.Contains(c.Id)
                }).ToList()
            };

            return model_Result<TeacherAssignmentMatrixViewModel>.Success(vm);
        }

        public async Task<model_Result<int>> SaveTeacherAssignmentsAsync(
            SaveTeacherAssignmentsInputModel model,
            UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền lưu phân công giảng dạy.");
            }

            var teacher = await _db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == model.TeacherId && u.Role == UserRole.Teacher && u.IsActive);

            if (teacher == null || !teacher.SchoolId.HasValue)
            {
                return model_Result<int>.Fail("Không tìm thấy giáo viên hợp lệ.");
            }

            if (!CanManageSchool(currentUser, teacher.SchoolId.Value))
            {
                return model_Result<int>.Fail("Bạn không có quyền phân công giáo viên của trường khác.");
            }

            string targetYear = model.SchoolYear.Trim();
            var selectedIds = (model.ClassIds ?? new List<int>()).Distinct().ToList();

            // Chỉ giữ các ClassId thực sự thuộc đúng trường của giáo viên
            var validClassIds = await _db.Classes
                .AsNoTracking()
                .Where(c => c.SchoolId == teacher.SchoolId.Value && selectedIds.Contains(c.Id) && c.IsActive)
                .Select(c => c.Id)
                .ToListAsync();

            var validSet = new HashSet<int>(validClassIds);

            var existingAssignments = await _db.TeacherClassAssignments
                .Where(a => a.TeacherId == model.TeacherId
                            && a.SubjectId == model.SubjectId
                            && a.SchoolYear == targetYear)
                .ToListAsync();

            // 1. Tắt các phân công bị bỏ tích, bật lại các phân công đã có nhưng từng bị tắt
            foreach (var item in existingAssignments)
            {
                bool shouldBeActive = validSet.Contains(item.ClassId);
                item.IsActive = shouldBeActive;
                if (shouldBeActive)
                {
                    item.AssignedAt = DateTime.Now;
                    item.AssignedByUserId = currentUser.UserId;
                    validSet.Remove(item.ClassId);
                }
            }

            // 2. Thêm mới các lớp chưa từng có bản ghi phân công
            foreach (int newClassId in validSet)
            {
                _db.TeacherClassAssignments.Add(new TeacherClassAssignment
                {
                    TeacherId = model.TeacherId,
                    ClassId = newClassId,
                    SubjectId = model.SubjectId,
                    SchoolYear = targetYear,
                    IsActive = true,
                    AssignedAt = DateTime.Now,
                    AssignedByUserId = currentUser.UserId
                });
            }

            await _db.SaveChangesAsync();
            await _gradingGrants.RevokeForTeacherAsync(model.TeacherId, "teacher_reassigned");
            return model_Result<int>.Success(validClassIds.Count, $"Đã lưu phân công {validClassIds.Count} lớp cho giáo viên {teacher.FullName}.");
        }

        /// <summary>
        /// TODO: Thay bằng đúng phương thức Hash mật khẩu đang dùng trong AuthService của dự án (VD: PasswordHelper.HashPassword(rawPassword)).
        /// </summary>
    }
}