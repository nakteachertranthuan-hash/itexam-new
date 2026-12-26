using System;
using System.IO;
using System.Data.Entity;
using System.Linq;
using System.Runtime.Caching;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Models;
using itexam_v2.Data;

namespace itexam_v2.Services.Admin
{
    internal static class AdminUserImportJobs
    {
        private static readonly object Gate = new object();
        private static readonly MemoryCache Jobs = MemoryCache.Default;

        private static string Key(int userId) => "AdminUserImport:" + userId;

        internal static model_Result<Guid> Start(byte[] file, string fileName, int? schoolId, string schoolYear,
            UserSessionModel owner, string sessionId)
        {
            if (owner == null || !owner.IsAdmin || owner.UserId <= 0 ||
                string.IsNullOrWhiteSpace(owner.SecurityStamp) || string.IsNullOrWhiteSpace(sessionId))
                return model_Result<Guid>.Fail("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");

            var scope = new UserSessionModel
            { UserId = owner.UserId, Role = owner.Role, SchoolId = owner.SchoolId, SecurityStamp = owner.SecurityStamp };
            var upload = new AdminUserImportUpload(file, AdminUserImportService.ResolveSchoolId(scope, schoolId), schoolYear);
            var job = new AdminUserImportJob(scope, sessionId, upload);
            string key = Key(scope.UserId);
            lock (Gate)
            {
                if (Jobs.Get(key) is AdminUserImportJob current)
                {
                    if (current.Result == null)
                    {
                        return current.HandleConcurrentStart(owner, sessionId, upload);
                    }
                }
                Jobs.Set(key, job, ObjectCache.InfiniteAbsoluteExpiration);

                try
                {
                    HostingEnvironment.QueueBackgroundWorkItem(stopping =>
                        RunAsync(job, key, file, fileName, schoolId, schoolYear, scope, stopping));
                }
                catch (Exception ex)
                {
                    Jobs.Remove(key);
                    return model_Result<Guid>.Fail(AdminUserImportService.DescribeFailure(ex, "bắt đầu nhập tài khoản"));
                }
            }
            return model_Result<Guid>.Success(job.Id, "Đang chờ xử lý tệp.");
        }

        private static async Task RunAsync(AdminUserImportJob job, string key, byte[] file, string fileName,
            int? schoolId, string schoolYear, UserSessionModel owner, CancellationToken stopping)
        {
            model_Result<AdminImportResultViewModel> result;
            try
            {
                stopping.ThrowIfCancellationRequested();
                using (var db = new ItExamDbContext())
                using (var stream = new MemoryStream(file, writable: false))
                {
                    // Reject a queued job whose owner has been revoked or whose
                    // role/school changed before execution. Batch-level fencing
                    // and durable recovery require a separate transactional job store.
                    var currentOwner = await db.Users.AsNoTracking().Where(u => u.Id == owner.UserId)
                        .Select(u => new { u.IsActive, u.Role, u.SchoolId, u.SecurityStamp })
                        .SingleOrDefaultAsync(stopping);
                    if (currentOwner == null || !currentOwner.IsActive || currentOwner.Role != owner.Role ||
                        currentOwner.SchoolId != owner.SchoolId ||
                        !string.Equals(currentOwner.SecurityStamp, owner.SecurityStamp, StringComparison.Ordinal))
                        result = model_Result<AdminImportResultViewModel>.Fail("Phiên yêu cầu nhập không còn hiệu lực.");
                    else
                        result = await new AdminUserImportService(db).ExecuteAsync(stream, fileName, schoolId, schoolYear,
                            owner, job.Report, stopping);
                }
            }
            catch (Exception ex)
            {
                result = model_Result<AdminImportResultViewModel>.Fail(
                    AdminUserImportService.DescribeFailure(ex, "kiểm tra tệp và dữ liệu để nhập"));
            }

            lock (Gate)
            {
                job.Complete(result);
                if (ReferenceEquals(Jobs.Get(key), job))
                    Jobs.Set(key, job, DateTimeOffset.UtcNow.AddMinutes(30));
            }
        }

        internal static AdminUserImportProgress Find(Guid id, UserSessionModel owner, string sessionId)
        {
            if (owner != null && Jobs.Get(Key(owner.UserId)) is AdminUserImportJob job &&
                job.Id == id && job.IsOwnedBy(owner, sessionId))
                return job.Progress;
            return null;
        }
    }

    internal sealed class AdminUserImportUpload
    {
        private readonly byte[] _digest;
        private readonly int? _schoolId;
        private readonly string _schoolYear;

        internal AdminUserImportUpload(byte[] file, int? schoolId, string schoolYear)
        {
            using (var hash = SHA256.Create())
                _digest = hash.ComputeHash(file);
            _schoolId = schoolId;
            _schoolYear = schoolYear?.Trim() ?? string.Empty;
        }

        internal bool Matches(AdminUserImportUpload other)
        {
            return _schoolId == other._schoolId && _schoolYear == other._schoolYear &&
                _digest.SequenceEqual(other._digest);
        }
    }

    internal sealed class AdminUserImportJob
    {
        private readonly int _userId;
        private readonly int? _schoolId;
        private readonly string _sessionId;
        private readonly string _securityStamp;
        private readonly AdminUserImportUpload _upload;
        private AdminUserImportProgress _progress = new AdminUserImportProgress();

        internal AdminUserImportJob(UserSessionModel owner, string sessionId, AdminUserImportUpload upload = null)
        {
            _userId = owner.UserId;
            _schoolId = owner.SchoolId;
            _sessionId = sessionId;
            _securityStamp = owner.SecurityStamp;
            _upload = upload;
        }

        internal Guid Id { get; } = Guid.NewGuid();
        internal AdminUserImportProgress Progress => Volatile.Read(ref _progress);
        internal model_Result<AdminImportResultViewModel> Result => Progress.Result;

        internal bool IsOwnedBy(UserSessionModel user, string sessionId)
        {
            return user != null && user.IsAdmin && user.UserId == _userId && user.SchoolId == _schoolId &&
                !string.IsNullOrWhiteSpace(_sessionId) && !string.IsNullOrWhiteSpace(_securityStamp) &&
                string.Equals(_sessionId, sessionId, StringComparison.Ordinal) &&
                string.Equals(_securityStamp, user.SecurityStamp, StringComparison.Ordinal);
        }

        internal model_Result<Guid> HandleConcurrentStart(UserSessionModel owner, string sessionId, AdminUserImportUpload upload)
        {
            return IsOwnedBy(owner, sessionId) && _upload?.Matches(upload) == true
                ? model_Result<Guid>.Success(Id, "Đang có lượt nhập được xử lý.")
                : model_Result<Guid>.Fail("Đang có một lượt nhập chưa hoàn tất. Vui lòng chờ lượt nhập đó hoàn tất trước khi nhập tệp khác.");
        }

        internal void Report(int processed, int total, int created, int errors)
        {
            Volatile.Write(ref _progress, new AdminUserImportProgress(processed, total, created, errors));
        }

        internal void Complete(model_Result<AdminImportResultViewModel> result)
        {
            var current = Progress;
            var data = result.Data;
            Volatile.Write(ref _progress, new AdminUserImportProgress(data?.Rows.Count ?? current.Processed,
                data?.TotalRows ?? current.Total, data?.CreatedRows ?? current.Created, data?.ErrorRows ?? current.Errors, result));
        }
    }

    internal sealed class AdminUserImportProgress
    {
        internal AdminUserImportProgress(int processed = 0, int total = 0, int created = 0, int errors = 0,
            model_Result<AdminImportResultViewModel> result = null)
        {
            Processed = processed;
            Total = total;
            Created = created;
            Errors = errors;
            Result = result;
        }

        public int Processed { get; }
        public int Total { get; }
        public int Created { get; }
        public int Errors { get; }
        public model_Result<AdminImportResultViewModel> Result { get; }
    }
}
