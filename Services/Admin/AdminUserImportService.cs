using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Validation;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
    }

    /// <summary>
    /// Nhập tài khoản HS/GV từ Excel trong phạm vi trường của Admin. Bước lưu đọc và kiểm tra lại tệp trên máy chủ,
    /// không tin kết quả xem trước từ trình duyệt.
    /// </summary>
    public class AdminUserImportService : IAdminUserImportService
    {
        private const int MaxEmailAttempts = 5;
        internal const int BatchSize = 50;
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
            var prepared = await PrepareAsync(file, fileName, schoolId, schoolYear, currentUser, CancellationToken.None);
            if (!prepared.IsSuccess) return model_Result<AdminImportResultViewModel>.Fail(prepared.Message);

            var p = prepared.Data;
            var vm = NewResult(p);
            vm.Rows = p.Rows.Select(AdminUserImport.ToResult).ToList();
            return model_Result<AdminImportResultViewModel>.Success(vm,
                vm.ErrorRows == 0 ? "Tất cả " + vm.ValidRows + " dòng hợp lệ." : vm.ErrorRows + " dòng bị lỗi, " + vm.ValidRows + " dòng hợp lệ.");
        }

        internal async Task<model_Result<AdminImportResultViewModel>> ExecuteAsync(Stream file, string fileName, int? schoolId, string schoolYear,
            UserSessionModel currentUser, Action<int, int, int, int> report, CancellationToken stopping)
        {
            if(AdminImportGate.ReadMode(_db)!=AdminImportMode.Legacy)
                return model_Result<AdminImportResultViewModel>.Fail("Nhập tài khoản đang tạm dừng hoặc yêu cầu giao diện mới.");
            var prepared = await PrepareAsync(file, fileName, schoolId, schoolYear, currentUser, stopping);
            if (!prepared.IsSuccess) return model_Result<AdminImportResultViewModel>.Fail(prepared.Message);

            var p = prepared.Data;
            var vm = NewResult(p);
            vm.ValidRows = 0;
            vm.ErrorRows = 0;
            report(0, vm.TotalRows, 0, 0);
            string failure = null;
            var hashingOptions = new ParallelOptions
            {
                CancellationToken = stopping,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4)
            };

            try
            {
                string defaultPasswordHash = PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword);
                foreach (var batch in Batches(p.Rows))
                {
                    stopping.ThrowIfCancellationRequested();
                    var pending = new List<PendingAccount>();
                    foreach (var row in batch)
                    {
                        var result = AdminUserImport.ToResult(row);
                        if (!row.IsValid)
                        {
                            RecordRow(vm, result);
                            continue;
                        }

                        pending.Add(new PendingAccount
                        {
                            Result = result,
                            User = new AppUser
                            {
                                Username = row.Username,
                                FullName = row.FullName,
                                Role = row.Role.Value,
                                SchoolId = p.SchoolId,
                                ClassId = row.ClassId,
                                SubjectId = row.SubjectId,
                                PasswordHash = defaultPasswordHash
                            }
                        });
                    }

                    await AssignBatchEmailsAsync(pending, stopping);
                    var ready = pending.Where(x => x.User.Email != null).ToList();
                    foreach (var account in pending.Where(x => x.User.Email == null))
                        FinishAccount(vm, account, EmailUnavailable);

                    Parallel.ForEach(ready, hashingOptions, account =>
                    {
                        account.Code = AccountActivation.GenerateCode();
                        account.User.ActivationCodeHash = AccountActivation.HashCode(account.Code);
                    });
                    if (ready.Count > 0)
                    {
                        try
                        {
                            await BulkSaveUsersAsync(ready.Select(x => x.User).ToArray(), stopping);
                            foreach (var account in ready)
                                FinishAccount(vm, account, null);
                        }
                        catch (SqlException ex) when (HasSqlError(ex, 2601, 2627, 547))
                        {
                            await SaveIndividuallyAsync(ready, vm, report, stopping);
                            continue;
                        }
                        catch (DbUpdateException ex) when (IsRowConstraint(ex))
                        {
                            await SaveIndividuallyAsync(ready, vm, report, stopping);
                            continue;
                        }
                        catch (DbEntityValidationException)
                        {
                            await SaveIndividuallyAsync(ready, vm, report, stopping);
                            continue;
                        }
                    }
                    report(vm.Rows.Count, vm.TotalRows, vm.CreatedRows, vm.ErrorRows);
                }
            }
            catch (Exception ex)
            {
                failure = DescribeFailure(ex, "lưu danh sách");
            }

            vm.Rows = vm.Rows.OrderBy(r => r.RowNumber).ToList();
            var created = vm.Rows.Where(r => r.Status == "created").ToList();
            if (created.Count > 0)
            {
                try
                {
                    vm.ActivationCodesXlsxBase64 = Convert.ToBase64String(AdminUserImport.BuildActivationCodesWorkbook(created));
                }
                catch (Exception ex)
                {
                    failure = (failure == null ? "" : failure + " ") +
                        DescribeFailure(ex, "tạo tệp mã kích hoạt") + " Mã vẫn có trong bảng kết quả.";
                }
            }

            string summary = "Đã tạo " + vm.CreatedRows + " tài khoản, " + vm.ErrorRows + " dòng lỗi.";
            return failure == null
                ? model_Result<AdminImportResultViewModel>.Success(vm, summary)
                : model_Result<AdminImportResultViewModel>.Fail(failure + " " + summary +
                    " Đã xử lý " + vm.Rows.Count + "/" + vm.TotalRows + " dòng. Hãy kiểm tra danh sách tài khoản trước khi thử lại.", vm);
        }

        private const string EmailUnavailable = "Không tạo được email riêng cho tài khoản, vui lòng thử lại.";

        internal static IEnumerable<T[]> Batches<T>(IList<T> items)
        {
            for (int offset = 0; offset < items.Count; offset += BatchSize)
                yield return items.Skip(offset).Take(BatchSize).ToArray();
        }

        private sealed class PendingAccount
        {
            public AppUser User { get; set; }
            public AdminImportRowResult Result { get; set; }
            public string Code { get; set; }
        }

        private static void RecordRow(AdminImportResultViewModel vm, AdminImportRowResult result)
        {
            vm.Rows.Add(result);
            if (result.Status == "created")
            {
                vm.CreatedRows++;
                vm.ValidRows++;
            }
            else vm.ErrorRows++;
        }

        private static void FinishAccount(AdminImportResultViewModel vm, PendingAccount account, string error)
        {
            account.Result.Status = error == null ? "created" : "error";
            account.Result.Message = error ?? "Đã tạo tài khoản.";
            account.Result.ActivationCode = error == null ? account.Code : null;
            RecordRow(vm, account.Result);
        }

        private async Task AssignBatchEmailsAsync(List<PendingAccount> pending, CancellationToken stopping)
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unassigned = pending;
            for (int attempt = 0; attempt < MaxEmailAttempts && unassigned.Count > 0; attempt++)
            {
                var candidates = new Dictionary<string, PendingAccount>(StringComparer.OrdinalIgnoreCase);
                var retry = new List<PendingAccount>();
                foreach (var account in unassigned)
                {
                    string email = AdminUserImport.GenerateEmail(account.User.Role);
                    if (reserved.Add(email))
                        candidates.Add(email, account);
                    else
                        retry.Add(account);
                }

                if (candidates.Count > 0)
                {
                    var emails = candidates.Keys.ToArray();
                    var taken = new HashSet<string>(await _db.Users.AsNoTracking()
                        .Where(u => emails.Contains(u.Email)).Select(u => u.Email).ToListAsync(stopping),
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var candidate in candidates)
                    {
                        if (taken.Contains(candidate.Key))
                            retry.Add(candidate.Value);
                        else
                            candidate.Value.User.Email = candidate.Key;
                    }
                }
                unassigned = retry;
            }
        }

        private async Task BulkSaveUsersAsync(AppUser[] users, CancellationToken stopping)
        {
            if (!(_db.Database.Connection is SqlConnection connection))
            {
                throw new AdminImportGateException();
            }

            using (var rows = new DataTable())
            {
                rows.Columns.Add(nameof(AppUser.Username), typeof(string));
                rows.Columns.Add(nameof(AppUser.PasswordHash), typeof(string));
                rows.Columns.Add(nameof(AppUser.FullName), typeof(string));
                rows.Columns.Add(nameof(AppUser.Email), typeof(string));
                rows.Columns.Add(nameof(AppUser.Role), typeof(int));
                rows.Columns.Add(nameof(AppUser.SchoolId), typeof(int));
                rows.Columns.Add(nameof(AppUser.ClassId), typeof(int));
                rows.Columns.Add(nameof(AppUser.SubjectId), typeof(int));
                rows.Columns.Add(nameof(AppUser.SecurityStamp), typeof(string));
                rows.Columns.Add(nameof(AppUser.IsActive), typeof(bool));
                rows.Columns.Add(nameof(AppUser.CreatedAt), typeof(DateTime));
                rows.Columns.Add(nameof(AppUser.GoogleLinkPromptHandled), typeof(bool));
                rows.Columns.Add(nameof(AppUser.ActivationCodeHash), typeof(string));
                foreach (var user in users)
                    rows.Rows.Add(user.Username, user.PasswordHash, user.FullName, user.Email, (int)user.Role,
                        user.SchoolId, user.ClassId, user.SubjectId, user.SecurityStamp, user.IsActive, user.CreatedAt,
                        user.GoogleLinkPromptHandled, user.ActivationCodeHash);

                using (var transaction = _db.Database.BeginTransaction())
                using (var bulk = new SqlBulkCopy(connection,
                    SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers | SqlBulkCopyOptions.KeepNulls,
                    (SqlTransaction)transaction.UnderlyingTransaction))
                {
                    AdminImportGate.RequireLegacy(connection,(SqlTransaction)transaction.UnderlyingTransaction);
                    bulk.DestinationTableName = "[dbo].[Users]";
                    bulk.BulkCopyTimeout = _db.Database.CommandTimeout ?? bulk.BulkCopyTimeout;
                    foreach (DataColumn column in rows.Columns)
                        bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);

                    await bulk.WriteToServerAsync(rows, stopping);
                    transaction.Commit();
                }
            }
        }

        private async Task SaveUsersAsync(AppUser[] users, CancellationToken stopping)
        {
            if(!(_db.Database.Connection is SqlConnection connection))throw new AdminImportGateException();
            using(var transaction=_db.Database.BeginTransaction())
            {
                AdminImportGate.RequireLegacy(connection,(SqlTransaction)transaction.UnderlyingTransaction);
                _db.Users.AddRange(users);
                try
                {
                    await _db.SaveChangesAsync(stopping);
                    transaction.Commit();
                }
                finally
                {
                    foreach (var user in users)
                        _db.Entry(user).State = EntityState.Detached;
                }
            }
        }

        private async Task SaveIndividuallyAsync(List<PendingAccount> ready, AdminImportResultViewModel vm,
            Action<int, int, int, int> report, CancellationToken stopping)
        {
            foreach (var account in ready)
            {
                stopping.ThrowIfCancellationRequested();
                string error = await SaveSingleAsync(account.User, stopping);
                FinishAccount(vm, account, error);
                report(vm.Rows.Count, vm.TotalRows, vm.CreatedRows, vm.ErrorRows);
            }
        }

        private async Task<string> SaveSingleAsync(AppUser user, CancellationToken stopping)
        {
            for (int attempt = 0; attempt < MaxEmailAttempts; attempt++)
            {
                try
                {
                    await SaveUsersAsync(new[] { user }, stopping);
                    return null;
                }
                catch (DbEntityValidationException ex)
                {
                    return "Dữ liệu tài khoản không hợp lệ (" +
                        string.Join(", ", ex.EntityValidationErrors.SelectMany(e => e.ValidationErrors)
                            .Select(e => e.PropertyName).Distinct()) + ").";
                }
                catch (DbUpdateException ex) when (IsRowConstraint(ex))
                {
                    var sql = FindSqlException(ex);
                    if (HasSqlError(sql, 547))
                        return "Dữ liệu không còn thỏa ràng buộc (trường, lớp hoặc môn học có thể đã thay đổi; SQL 547).";

                    string username = user.Username;
                    if (await _db.Users.AnyAsync(u => u.Username == username, stopping))
                        return "Tên đăng nhập \"" + username + "\" đã tồn tại.";

                    string email = user.Email;
                    if (!await _db.Users.AnyAsync(u => u.Email == email, stopping))
                        return DescribeFailure(ex, "lưu tài khoản");
                    user.Email = AdminUserImport.GenerateEmail(user.Role);
                }
            }
            return EmailUnavailable;
        }

        private static bool HasSqlError(SqlException ex, params int[] numbers)
        {
            return ex.Errors.Cast<SqlError>().Any(e => numbers.Contains(e.Number));
        }

        private static bool IsRowConstraint(DbUpdateException ex)
        {
            var sql = FindSqlException(ex);
            return sql != null && HasSqlError(sql, 2601, 2627, 547);
        }

        private static SqlException FindSqlException(Exception ex)
        {
            for (var cause = ex; cause != null; cause = cause.InnerException)
            {
                if (cause is SqlException sql) return sql;
            }
            return null;
        }

        internal static string DescribeFailure(Exception ex, string stage)
        {
            var cause = ex.GetBaseException();
            var sql = FindSqlException(ex);
            string incident = SafeErrors.Report(ex, "Admin.ExcelImport");
            if (cause is OperationCanceledException)
                return "Máy chủ dừng xử lý trước khi hoàn tất.";
            if (sql != null && HasSqlError(sql, -2))
                return "Cơ sở dữ liệu quá thời gian chờ khi " + stage + " (Mã sự cố: " + incident + ").";
            return "Không thể " + stage + " (Mã sự cố: " + incident + ").";
        }

        internal sealed class Prepared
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

        // Only the dormant durable parser calls this bounded variant. Existing
        // preview/execute preserve their current parser and lookup semantics.
        internal Task<model_Result<Prepared>> PrepareDurableAsync(Stream file,string fileName,int? schoolId,string schoolYear,
            UserSessionModel currentUser,CancellationToken stopping) =>
            PrepareAsync(file,fileName,schoolId,schoolYear,currentUser,stopping,true);

        private async Task<model_Result<Prepared>> PrepareAsync(Stream file, string fileName, int? schoolId, string schoolYear,
            UserSessionModel currentUser, CancellationToken stopping,bool durableBounded=false)
        {
            var school = await ResolveSchoolAsync(currentUser, schoolId, stopping);
            if (!school.IsSuccess) return model_Result<Prepared>.Fail(school.Message);

            if (file == null || string.IsNullOrWhiteSpace(fileName))
                return model_Result<Prepared>.Fail("Vui lòng chọn tệp Excel (.xlsx).");
            if (!string.Equals(Path.GetExtension(fileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
                return model_Result<Prepared>.Fail("Chỉ nhận tệp Excel .xlsx.");
            if (file.CanSeek && file.Length > AdminUserImport.MaxFileBytes)
                return model_Result<Prepared>.Fail("Tệp vượt quá " + (AdminUserImport.MaxFileBytes / 1024 / 1024) + " MB.");

            stopping.ThrowIfCancellationRequested();
            var parsed = durableBounded ? AdminUserImport.ParseDurable(file) : AdminUserImport.Parse(file);
            if (!parsed.IsSuccess) return model_Result<Prepared>.Fail(parsed.Message);

            string year = NormalizeYear(schoolYear);
            var lookup = new AdminImportLookup();
            foreach (var c in await ClassesQuery(school.Data.Id, year).Select(c => new { c.Id, c.ClassName }).ToListAsync(stopping))
                lookup.AddClass(c.Id, c.ClassName);
            foreach (var s in await _db.Subjects.AsNoTracking().Where(s => s.IsActive).Select(s => new { s.Id, s.SubjectCode }).ToListAsync(stopping))
                lookup.AddSubject(s.Id, s.SubjectCode);

            var usernames = parsed.Data.Where(r => !string.IsNullOrEmpty(r.Username)).Select(r => r.Username).Distinct().ToList();
            if (usernames.Count > 0)
                lookup.ExistingUsernames.UnionWith(await _db.Users.AsNoTracking().Where(u => usernames.Contains(u.Username))
                    .Select(u => u.Username).ToListAsync(stopping));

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

        private async Task<model_Result<School>> ResolveSchoolAsync(UserSessionModel currentUser, int? requestedSchoolId,
            CancellationToken stopping = default)
        {
            if (currentUser == null || !currentUser.IsAdmin)
                return model_Result<School>.Fail("Bạn không có quyền nhập tài khoản.");

            int? id = ResolveSchoolId(currentUser, requestedSchoolId);
            if (!id.HasValue)
                return model_Result<School>.Fail("Vui lòng chọn Trường học trước khi nhập tài khoản.");

            int schoolId = id.Value;
            var school = await _db.Schools.AsNoTracking().FirstOrDefaultAsync(s => s.Id == schoolId, stopping);
            if (school == null || !AdminManageService.CanManageSchool(currentUser, school.Id))
                return model_Result<School>.Fail("Không tìm thấy trường học trong phạm vi quản lý của bạn.");
            if (!school.IsActive)
                return model_Result<School>.Fail("Trường học đang bị khóa.");

            return model_Result<School>.Success(school, "OK");
        }
    }
}
