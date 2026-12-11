using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;

namespace itexam_v2.Services.Admin
{
    public class StudentAccountItem
    {
        public int Id { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public bool RequiresActivation { get; set; }
    }

    public class ActivationReissueResult
    {
        public List<AdminImportRowResult> Rows { get; set; } = new List<AdminImportRowResult>();
        public int ReissuedCount { get; set; }
        public int SkippedCount { get; set; }
        public string ActivationCodesXlsxBase64 { get; set; }
    }

    public interface IActivationReissueService
    {
        Task<model_Result<List<StudentAccountItem>>> ListStudentAccountsAsync(int classId, UserSessionModel currentUser);
        Task<model_Result<ActivationReissueResult>> ReissueAsync(IEnumerable<int> userIds, UserSessionModel currentUser);
        Task<model_Result<bool>> ResetStudentPasswordAsync(int studentId, UserSessionModel currentUser);
        Task<model_Result<bool>> ActivateStudentWithDefaultPasswordAsync(int studentId, UserSessionModel currentUser);
    }

    /// <summary>
    /// Cấp lại mã kích hoạt cho tài khoản chưa kích hoạt (mất mã): Admin trường trong trường mình (Admin hệ thống không có quyền này),
    /// giáo viên cho học sinh lớp được phân công.
    /// </summary>
    public class ActivationReissueService : IActivationReissueService
    {
        public const int MaxUsersPerRequest = 1000;
        public const string StudentActivationPassword = "123456@";

        private readonly ItExamDbContext _db;
        private readonly AccessScopeService _accessScope;

        public ActivationReissueService(ItExamDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _accessScope = new AccessScopeService(_db);
        }

        public static bool CanManage(AppUser user, UserSessionModel currentUser, ICollection<int> teacherClassIds)
        {
            if (user == null || currentUser == null) return false;
            if (currentUser.IsAdmin)
                return currentUser.SchoolId.HasValue && user.Role != UserRole.Admin && user.SchoolId == currentUser.SchoolId;
            if (currentUser.IsTeacher)
                return currentUser.SchoolId.HasValue && user.SchoolId == currentUser.SchoolId &&
                    user.Role == UserRole.Student && user.ClassId.HasValue && teacherClassIds != null &&
                    teacherClassIds.Contains(user.ClassId.Value);
            return false;
        }

        public async Task<model_Result<List<StudentAccountItem>>> ListStudentAccountsAsync(int classId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsTeacher || !currentUser.SchoolId.HasValue ||
                !await _accessScope.CanManageStudentAccountsInClassAsync(currentUser, classId))
            {
                return model_Result<List<StudentAccountItem>>.Fail("Bạn không được phân công phụ trách lớp học này.");
            }

            int? schoolId = currentUser.SchoolId;
            var items = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Student && u.ClassId == classId && u.IsActive && u.SchoolId == schoolId)
                .OrderBy(u => u.FullName)
                .ThenBy(u => u.Username)
                .Select(u => new StudentAccountItem
                {
                    Id = u.Id,
                    Username = u.Username,
                    FullName = u.FullName,
                    RequiresActivation = u.ActivationCodeHash != null && u.ActivationCodeHash != ""
                })
                .ToListAsync();
            return model_Result<List<StudentAccountItem>>.Success(items);
        }

        public async Task<model_Result<bool>> ResetStudentPasswordAsync(int studentId, UserSessionModel currentUser)
        {
            const string unavailable = "Tài khoản không thuộc phạm vi bạn quản lý hoặc đã bị khóa.";
            if (currentUser == null || !currentUser.IsTeacher || !currentUser.SchoolId.HasValue || studentId <= 0)
                return model_Result<bool>.Fail(unavailable);

            var teacherClassIds = await _accessScope.GetStudentAccountClassIdsAsync(currentUser);
            var student = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == studentId);
            if (!TryResetStudentPassword(student, currentUser, teacherClassIds))
                return model_Result<bool>.Fail(unavailable);

            int changed = await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Users SET PasswordHash = @p0, SecurityStamp = @p1, UpdatedAt = @p2 " +
                "WHERE Id = @p3 AND Role = @p4 AND IsActive = 1 AND SchoolId = @p5 AND ClassId = @p6",
                student.PasswordHash, student.SecurityStamp, student.UpdatedAt, student.Id,
                (int)UserRole.Student, student.SchoolId.Value, student.ClassId.Value);

            return changed == 1
                ? model_Result<bool>.Success(true, "Đã đặt lại mật khẩu về " + AdminUserImport.DefaultPassword + ".")
                : model_Result<bool>.Fail(unavailable);
        }

        internal static bool TryResetStudentPassword(AppUser student, UserSessionModel currentUser, ICollection<int> teacherClassIds)
        {
            if (currentUser == null || !currentUser.IsTeacher || !CanManage(student, currentUser, teacherClassIds) || !student.IsActive)
                return false;

            student.PasswordHash = PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword);
            student.SecurityStamp = Guid.NewGuid().ToString("N");
            student.UpdatedAt = DateTime.Now;
            return true;
        }

        public async Task<model_Result<bool>> ActivateStudentWithDefaultPasswordAsync(int studentId, UserSessionModel currentUser)
        {
            const string unavailable = "Tài khoản không còn chờ kích hoạt, đã bị khóa hoặc không thuộc phạm vi bạn quản lý.";
            if (currentUser == null || !currentUser.SchoolId.HasValue ||
                (!currentUser.IsAdmin && !currentUser.IsTeacher) || studentId <= 0)
                return model_Result<bool>.Fail(unavailable);

            var teacherClassIds = currentUser.IsTeacher
                ? await _accessScope.GetStudentAccountClassIdsAsync(currentUser)
                : null;
            var student = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == studentId);
            string pendingCodeHash = student?.ActivationCodeHash;
            if (!TryActivateStudentWithDefaultPassword(student, currentUser, teacherClassIds))
                return model_Result<bool>.Fail(unavailable);

            int changed = await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Users SET PasswordHash = @p0, ActivationCodeHash = NULL, SecurityStamp = @p1, UpdatedAt = @p2 " +
                "WHERE Id = @p3 AND Role = @p4 AND IsActive = 1 AND ActivationCodeHash = @p5 AND SchoolId = @p6 " +
                "AND ((@p7 IS NULL AND ClassId IS NULL) OR ClassId = @p7)",
                student.PasswordHash, student.SecurityStamp, student.UpdatedAt, student.Id, (int)UserRole.Student,
                pendingCodeHash, student.SchoolId.Value, (object)student.ClassId ?? DBNull.Value);

            return changed == 1
                ? model_Result<bool>.Success(true, "Đã kích hoạt tài khoản học sinh.")
                : model_Result<bool>.Fail(unavailable);
        }

        internal static bool TryActivateStudentWithDefaultPassword(AppUser student, UserSessionModel currentUser, ICollection<int> teacherClassIds)
        {
            if (student?.Role != UserRole.Student || !AccountActivation.CanReissue(student) ||
                !CanManage(student, currentUser, teacherClassIds))
                return false;

            AccountActivation.CompleteActivation(student, StudentActivationPassword);
            return true;
        }

        public async Task<model_Result<ActivationReissueResult>> ReissueAsync(IEnumerable<int> userIds, UserSessionModel currentUser)
        {
            if (currentUser == null || (!currentUser.IsAdmin && !currentUser.IsTeacher))
            {
                return model_Result<ActivationReissueResult>.Fail("Bạn không có quyền cấp lại mã kích hoạt.");
            }

            var ids = (userIds ?? Enumerable.Empty<int>()).Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0)
            {
                return model_Result<ActivationReissueResult>.Fail("Vui lòng chọn tài khoản cần cấp lại mã kích hoạt.");
            }
            if (ids.Count > MaxUsersPerRequest)
            {
                return model_Result<ActivationReissueResult>.Fail("Mỗi lần chỉ cấp lại tối đa " + MaxUsersPerRequest + " tài khoản.");
            }

            ICollection<int> teacherClassIds = currentUser.IsTeacher
                ? new HashSet<int>(await _accessScope.GetStudentAccountClassIdsAsync(currentUser))
                : null;

            var users = await _db.Users.AsNoTracking()
                .Include(u => u.SchoolClass)
                .Include(u => u.Subject)
                .Where(u => ids.Contains(u.Id))
                .OrderBy(u => u.FullName)
                .ToListAsync();

            var vm = new ActivationReissueResult();
            var reissued = new List<AdminImportRowResult>();
            foreach (var user in users)
            {
                var row = new AdminImportRowResult
                {
                    Username = user.Username,
                    FullName = user.FullName,
                    Role = user.Role == UserRole.Teacher ? "Giáo viên" : "Học sinh",
                    ClassOrSubject = user.Role == UserRole.Teacher ? user.Subject?.SubjectCode : user.SchoolClass?.ClassName
                };

                if (!CanManage(user, currentUser, teacherClassIds))
                {
                    continue;
                }

                if (!AccountActivation.CanReissue(user))
                {
                    row.Status = "skipped";
                    row.Message = "Tài khoản đã kích hoạt hoặc đang bị khóa nên không cấp lại mã.";
                    vm.Rows.Add(row);
                    continue;
                }

                string code = AccountActivation.GenerateCode();
                int changed = await _db.Database.ExecuteSqlCommandAsync(
                    "UPDATE dbo.Users SET ActivationCodeHash = @p0, UpdatedAt = @p1 " +
                    "WHERE Id = @p2 AND ActivationCodeHash = @p3 AND IsActive = 1 AND Role = @p4 " +
                    "AND ((@p5 IS NULL AND SchoolId IS NULL) OR SchoolId = @p5) " +
                    "AND ((@p6 IS NULL AND ClassId IS NULL) OR ClassId = @p6)",
                    AccountActivation.HashCode(code), DateTime.Now, user.Id, user.ActivationCodeHash,
                    (int)user.Role, (object)user.SchoolId ?? DBNull.Value, (object)user.ClassId ?? DBNull.Value);
                if (changed != 1)
                {
                    row.Status = "skipped";
                    row.Message = "Tài khoản vừa được kích hoạt nên không cấp lại mã.";
                    vm.Rows.Add(row);
                    continue;
                }

                row.Status = "reissued";
                row.Message = "Đã cấp mã mới";
                row.ActivationCode = code;
                vm.Rows.Add(row);
                reissued.Add(row);
            }

            if (vm.Rows.Count == 0)
            {
                return model_Result<ActivationReissueResult>.Fail("Không có tài khoản nào thuộc phạm vi bạn quản lý.");
            }

            vm.ReissuedCount = reissued.Count;
            vm.SkippedCount = vm.Rows.Count - reissued.Count;
            if (reissued.Count > 0)
            {
                vm.ActivationCodesXlsxBase64 = Convert.ToBase64String(AdminUserImport.BuildActivationCodesWorkbook(reissued));
            }

            return model_Result<ActivationReissueResult>.Success(vm,
                "Đã cấp lại " + vm.ReissuedCount + " mã kích hoạt" + (vm.SkippedCount > 0 ? ", bỏ qua " + vm.SkippedCount + " tài khoản." : "."));
        }
    }
}
