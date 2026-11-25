using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Admin
{
    public interface IAdminUserImportService
    {
        Task<model_Result<byte[]>> BuildTemplateAsync(int? schoolId, string schoolYear, UserSessionModel currentUser);
        Task<model_Result<AdminImportResultViewModel>> PreviewAsync(Stream file, string fileName, int? schoolId, string schoolYear, UserSessionModel currentUser);
        Task<model_Result<AdminImportResultViewModel>> ExecuteAsync(Stream file, string fileName, int? schoolId, string schoolYear, UserSessionModel currentUser);
    }

    /// <summary>
    /// Nhập tài khoản HS/GV từ Excel trong phạm vi trường của Admin. Bước lưu đọc và kiểm tra lại tệp trên máy chủ,
    /// không tin kết quả xem trước từ trình duyệt.
    /// </summary>
    public class AdminUserImportService : IAdminUserImportService
    {
        private const int MaxEmailAttempts = 5;
        private readonly ItExamDbContext _db;

        public AdminUserImportService(ItExamDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        internal static int? ResolveSchoolId(UserSessionModel currentUser, int? requestedSchoolId)
        {
            if (currentUser == null || !currentUser.IsAdmin) return null;
            if (currentUser.SchoolId.HasValue) return currentUser.SchoolId.Value;
            return requestedSchoolId > 0 ? requestedSchoolId : null;
        }

        public async Task<model_Result<byte[]>> BuildTemplateAsync(int? schoolId, string schoolYear, UserSessionModel currentUser)
        {
            var school = await ResolveSchoolAsync(currentUser, schoolId);
            if (!school.IsSuccess) return model_Result<byte[]>.Fail(school.Message);

            string year = NormalizeYear(schoolYear);
            var classes = await ClassesQuery(school.Data.Id, year)
                .OrderBy(c => c.Grade).ThenBy(c => c.ClassName)
                .Select(c => new { c.ClassName, c.Grade, c.SchoolYear })
                .ToListAsync();
            var subjects = await _db.Subjects.AsNoTracking().Where(s => s.IsActive)
                .OrderBy(s => s.SubjectCode)
                .Select(s => new AdminImportTemplateSubject { SubjectCode = s.SubjectCode, SubjectName = s.SubjectName })
                .ToListAsync();

            byte[] bytes = AdminUserImport.BuildTemplate(school.Data.SchoolName, year,
                classes.Select(c => new AdminImportTemplateClass { ClassName = c.ClassName, Grade = ((int)c.Grade).ToString(), SchoolYear = c.SchoolYear }),
                subjects);
            return model_Result<byte[]>.Success(bytes, "OK");
        }

        public async Task<model_Result<AdminImportResultViewModel>> PreviewAsync(Stream file, string fileName, int? schoolId, string schoolYear, UserSessionModel currentUser)
        {
            var prepared = await PrepareAsync(file, fileName, schoolId, schoolYear, currentUser);
            if (!prepared.IsSuccess) return model_Result<AdminImportResultViewModel>.Fail(prepared.Message);

            var p = prepared.Data;
            var vm = NewResult(p);
            vm.Rows = p.Rows.Select(AdminUserImport.ToResult).ToList();
            return model_Result<AdminImportResultViewModel>.Success(vm,
                vm.ErrorRows == 0 ? "Tất cả " + vm.ValidRows + " dòng hợp lệ." : vm.ErrorRows + " dòng bị lỗi, " + vm.ValidRows + " dòng hợp lệ.");
        }

        public async Task<model_Result<AdminImportResultViewModel>> ExecuteAsync(Stream file, string fileName, int? schoolId, string schoolYear, UserSessionModel currentUser)
        {
            var prepared = await PrepareAsync(file, fileName, schoolId, schoolYear, currentUser);
            if (!prepared.IsSuccess) return model_Result<AdminImportResultViewModel>.Fail(prepared.Message);

            var p = prepared.Data;
            var vm = NewResult(p);
            string defaultPasswordHash = PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword);

            foreach (var row in p.Rows)
            {
                var result = AdminUserImport.ToResult(row);
                vm.Rows.Add(result);
                if (!row.IsValid) continue;

                string code = AccountActivation.GenerateCode();
                var user = new AppUser
                {
                    Username = row.Username,
                    FullName = row.FullName,
                    Role = row.Role.Value,
                    SchoolId = p.SchoolId,
                    ClassId = row.ClassId,
                    SubjectId = row.SubjectId,
                    PasswordHash = defaultPasswordHash,
                    ActivationCodeHash = AccountActivation.HashCode(code),
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    IsActive = true,
                    CreatedAt = DateTime.Now
                };

                string error = await SaveWithUniqueEmailAsync(user);
                if (error == null)
                {
                    result.Status = "created";
                    result.Message = "Đã tạo tài khoản.";
                    result.ActivationCode = code;
                    vm.CreatedRows++;
                }
                else
                {
                    result.Status = "error";
                    result.Message = error;
                    vm.ValidRows--;
                    vm.ErrorRows++;
                }
            }

            var created = vm.Rows.Where(r => r.Status == "created").ToList();
            if (created.Count > 0)
                vm.ActivationCodesXlsxBase64 = Convert.ToBase64String(AdminUserImport.BuildActivationCodesWorkbook(created));

            return model_Result<AdminImportResultViewModel>.Success(vm,
                "Đã tạo " + vm.CreatedRows + " tài khoản, " + vm.ErrorRows + " dòng lỗi.");
        }

        private async Task<string> SaveWithUniqueEmailAsync(AppUser user)
        {
            for (int attempt = 0; attempt < MaxEmailAttempts; attempt++)
            {
                user.Email = AdminUserImport.GenerateEmail(user.Role);
                string email = user.Email;
                if (await _db.Users.AnyAsync(u => u.Email == email)) continue;

                _db.Users.Add(user);
                try
                {
                    await _db.SaveChangesAsync();
                    return null;
                }
                catch (DbUpdateException)
                {
                    _db.Entry(user).State = EntityState.Detached;
                    string username = user.Username;
                    if (await _db.Users.AnyAsync(u => u.Username == username))
                    {
                        return "Tên đăng nhập \"" + username + "\" đã tồn tại.";
                    }
                }
            }

            return "Không tạo được email riêng cho tài khoản, vui lòng thử lại.";
        }

        private class Prepared
        {
            public int SchoolId { get; set; }
            public string SchoolName { get; set; }
            public string SchoolYear { get; set; }
            public System.Collections.Generic.List<AdminImportRow> Rows { get; set; }
        }

        private static AdminImportResultViewModel NewResult(Prepared p)
        {
            int valid = p.Rows.Count(r => r.IsValid);
            return new AdminImportResultViewModel
            {
                SchoolName = p.SchoolName,
                SchoolYear = p.SchoolYear,
                TotalRows = p.Rows.Count,
                ValidRows = valid,
                ErrorRows = p.Rows.Count - valid
            };
        }

        private async Task<model_Result<Prepared>> PrepareAsync(Stream file, string fileName, int? schoolId, string schoolYear, UserSessionModel currentUser)
        {
            var school = await ResolveSchoolAsync(currentUser, schoolId);
            if (!school.IsSuccess) return model_Result<Prepared>.Fail(school.Message);

            if (file == null || string.IsNullOrWhiteSpace(fileName))
                return model_Result<Prepared>.Fail("Vui lòng chọn tệp Excel (.xlsx).");
            if (!string.Equals(Path.GetExtension(fileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
                return model_Result<Prepared>.Fail("Chỉ nhận tệp Excel .xlsx.");
            if (file.CanSeek && file.Length > AdminUserImport.MaxFileBytes)
                return model_Result<Prepared>.Fail("Tệp vượt quá " + (AdminUserImport.MaxFileBytes / 1024 / 1024) + " MB.");

            var parsed = AdminUserImport.Parse(file);
            if (!parsed.IsSuccess) return model_Result<Prepared>.Fail(parsed.Message);

            string year = NormalizeYear(schoolYear);
            var lookup = new AdminImportLookup();
            foreach (var c in await ClassesQuery(school.Data.Id, year).Select(c => new { c.Id, c.ClassName }).ToListAsync())
                lookup.AddClass(c.Id, c.ClassName);
            foreach (var s in await _db.Subjects.AsNoTracking().Where(s => s.IsActive).Select(s => new { s.Id, s.SubjectCode }).ToListAsync())
                lookup.AddSubject(s.Id, s.SubjectCode);

            var usernames = parsed.Data.Where(r => !string.IsNullOrEmpty(r.Username)).Select(r => r.Username).Distinct().ToList();
            foreach (string existing in await _db.Users.AsNoTracking().Where(u => usernames.Contains(u.Username)).Select(u => u.Username).ToListAsync())
                lookup.ExistingUsernames.Add(existing);

            AdminUserImport.Validate(parsed.Data, lookup);
            return model_Result<Prepared>.Success(new Prepared
            {
                SchoolId = school.Data.Id,
                SchoolName = school.Data.SchoolName,
                SchoolYear = year,
                Rows = parsed.Data
            }, "OK");
        }

        private IQueryable<SchoolClass> ClassesQuery(int schoolId, string schoolYear)
        {
            var q = _db.Classes.AsNoTracking().Where(c => c.SchoolId == schoolId && c.IsActive);
            return string.IsNullOrEmpty(schoolYear) ? q : q.Where(c => c.SchoolYear == schoolYear);
        }

        private static string NormalizeYear(string schoolYear)
        {
            return string.IsNullOrWhiteSpace(schoolYear) ? null : schoolYear.Trim();
        }

        private async Task<model_Result<School>> ResolveSchoolAsync(UserSessionModel currentUser, int? requestedSchoolId)
        {
            if (currentUser == null || !currentUser.IsAdmin)
                return model_Result<School>.Fail("Bạn không có quyền nhập tài khoản.");

            int? id = ResolveSchoolId(currentUser, requestedSchoolId);
            if (!id.HasValue)
                return model_Result<School>.Fail("Vui lòng chọn Trường học trước khi nhập tài khoản.");

            int schoolId = id.Value;
            var school = await _db.Schools.AsNoTracking().FirstOrDefaultAsync(s => s.Id == schoolId);
            if (school == null || !AdminManageService.CanManageSchool(currentUser, school.Id))
                return model_Result<School>.Fail("Không tìm thấy trường học trong phạm vi quản lý của bạn.");
            if (!school.IsActive)
                return model_Result<School>.Fail("Trường học đang bị khóa.");

            return model_Result<School>.Success(school, "OK");
        }
    }
}
