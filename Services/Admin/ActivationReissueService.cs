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
    public class PendingActivationItem
    {
        public int Id { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public string ClassName { get; set; }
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
        Task<model_Result<List<PendingActivationItem>>> ListPendingStudentsAsync(int classId, UserSessionModel currentUser);
        Task<model_Result<ActivationReissueResult>> ReissueAsync(IEnumerable<int> userIds, UserSessionModel currentUser);
    }

    /// <summary>
    /// Cấp lại mã kích hoạt cho tài khoản chưa kích hoạt (mất mã): Admin trường trong trường mình (Admin hệ thống không có quyền này),
    /// giáo viên cho học sinh lớp được phân công.
    /// </summary>
    public class ActivationReissueService : IActivationReissueService
    {
        public const int MaxUsersPerRequest = 1000;

        private readonly ItExamDbContext _db;
        private readonly IAccessScopeService _accessScope;

        public ActivationReissueService(ItExamDbContext db, IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        public static bool CanManage(AppUser user, UserSessionModel currentUser, ICollection<int> teacherClassIds)
        {
            if (user == null || currentUser == null) return false;
            if (currentUser.IsAdmin)
                return currentUser.SchoolId.HasValue && user.Role != UserRole.Admin && user.SchoolId == currentUser.SchoolId;
            if (currentUser.IsTeacher)
                return user.Role == UserRole.Student && user.ClassId.HasValue && teacherClassIds != null &&
                    teacherClassIds.Contains(user.ClassId.Value) &&
                    (!currentUser.SchoolId.HasValue || user.SchoolId == currentUser.SchoolId);
            return false;
        }

        public async Task<model_Result<List<PendingActivationItem>>> ListPendingStudentsAsync(int classId, UserSessionModel currentUser)
        {
            if (currentUser == null || !currentUser.IsTeacher || !await _accessScope.CanAccessClassAsync(currentUser, classId))
            {
                return model_Result<List<PendingActivationItem>>.Fail("Bạn không được phân công phụ trách lớp học này.");
            }

            int? schoolId = currentUser.SchoolId;
            var items = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Student && u.ClassId == classId && u.IsActive &&
                    u.ActivationCodeHash != null && (!schoolId.HasValue || u.SchoolId == schoolId))
                .OrderBy(u => u.FullName)
                .Select(u => new PendingActivationItem
                {
                    Id = u.Id,
                    Username = u.Username,
                    FullName = u.FullName,
                    ClassName = u.SchoolClass != null ? u.SchoolClass.ClassName : ""
                })
                .ToListAsync();
            return model_Result<List<PendingActivationItem>>.Success(items);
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
                ? new HashSet<int>(await _accessScope.GetAccessibleClassIdsAsync(currentUser))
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
