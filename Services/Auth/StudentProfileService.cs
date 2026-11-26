using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Runtime.Caching;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;

namespace itexam_v2.Services.Auth
{
    public interface IStudentProfileService
    {
        Task<model_Result<StudentProfileViewModel>> GetProfileAsync();
        Task<model_Result<string>> UploadAvatarAsync(byte[] rawBytes);
        Task<model_Result<bool>> RemoveAvatarAsync();
        Task<model_Result<AvatarFileResult>> GetMyAvatarAsync(string expectedVersion = null);
    }

    /// <summary>
    /// Quy tắc thuần túy cho hồ sơ học sinh, đổi mật khẩu và ảnh đại diện riêng tư (dễ kiểm thử đơn vị).
    /// </summary>
    public static class StudentProfileRules
    {
        public static string AvatarCacheKey(string objectKey) => $"AvatarBytes_{objectKey}";

        public static string AvatarVersionFor(string objectKey)
        {
            return string.IsNullOrWhiteSpace(objectKey)
                ? string.Empty
                : ((uint)objectKey.GetHashCode()).ToString("x");
        }

        public static string BuildAvatarFolderForStudent(int studentId)
        {
            return $"avatars/students/{studentId}";
        }

        public static bool CanOwnProfile(AppUser user, UserSessionModel session)
        {
            return user != null &&
                   session != null &&
                   user.IsActive &&
                   user.Role == UserRole.Student &&
                   session.IsStudent &&
                   user.Id == session.UserId;
        }

        public static bool IsAllowedAvatarVersion(string storedAvatarKey, string expectedVersion)
        {
            if (string.IsNullOrWhiteSpace(storedAvatarKey))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedVersion))
            {
                return true;
            }

            return string.Equals(
                AvatarVersionFor(storedAvatarKey),
                expectedVersion.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        public static model_Result<bool> ApplyLocalPasswordChange(
            AppUser user,
            string currentPassword,
            string newPassword,
            string confirmPassword)
        {
            if (user == null || !user.IsActive)
            {
                return model_Result<bool>.Fail("Tài khoản không hợp lệ hoặc đã bị khóa.");
            }

            if (string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                return model_Result<bool>.Fail("Tài khoản này chưa có mật khẩu ITExam. Hãy dùng mục Thiết lập mật khẩu.");
            }

            if (string.IsNullOrWhiteSpace(currentPassword) ||
                !PasswordHasherHelper.VerifyPassword(currentPassword, user.PasswordHash))
            {
                return model_Result<bool>.Fail("Mật khẩu hiện tại không chính xác.");
            }

            if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            if (PasswordHasherHelper.VerifyPassword(newPassword, user.PasswordHash))
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải khác mật khẩu hiện tại.");
            }

            user.PasswordHash = PasswordHasherHelper.HashPassword(newPassword);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
            return model_Result<bool>.Success(true);
        }

        public static model_Result<bool> ApplyInitialLocalPassword(
            AppUser user,
            string newPassword,
            string confirmPassword)
        {
            if (user == null || !user.IsActive)
            {
                return model_Result<bool>.Fail("Tài khoản không hợp lệ hoặc đã bị khóa.");
            }

            if (!string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                return model_Result<bool>.Fail("Tài khoản đã có mật khẩu ITExam. Vui lòng dùng mục Đổi mật khẩu.");
            }

            if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            user.PasswordHash = PasswordHasherHelper.HashPassword(newPassword);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
            return model_Result<bool>.Success(true);
        }

        /// <summary>
        /// Quy trình thay ảnh đại diện an toàn: chỉ cập nhật DB sau khi tải R2 thành công;
        /// nếu lưu DB thất bại sẽ dọn tệp mới và giữ nguyên ảnh cũ; chỉ xóa ảnh cũ sau khi DB đã lưu.
        /// </summary>
        public static async Task<model_Result<string>> ReplaceAvatarCoreAsync(
            AppUser user,
            byte[] rawBytes,
            IR2StorageService r2Storage,
            Func<Task> persistUserAsync)
        {
            if (user == null || !user.IsActive || user.Role != UserRole.Student)
            {
                return model_Result<string>.Fail("Chỉ học sinh đang hoạt động mới được đổi ảnh đại diện.");
            }

            var processed = AvatarImageProcessor.ValidateAndProcess(rawBytes);
            if (!processed.IsSuccess)
            {
                return model_Result<string>.Fail(processed.Message);
            }

            string newKey;
            try
            {
                newKey = await r2Storage.UploadBytesAsync(
                    processed.Data.Content,
                    processed.Data.ContentType,
                    processed.Data.Extension,
                    BuildAvatarFolderForStudent(user.Id),
                    $"student-{user.Id}");
            }
            catch
            {
                return model_Result<string>.Fail("Không thể tải ảnh lên bộ nhớ đám mây. Ảnh đại diện cũ vẫn được giữ nguyên.");
            }

            if (string.IsNullOrWhiteSpace(newKey))
            {
                return model_Result<string>.Fail("Không thể lưu ảnh đại diện mới. Ảnh đại diện cũ vẫn được giữ nguyên.");
            }

            string oldKey = user.AvatarKey;
            DateTime? oldUpdatedAt = user.UpdatedAt;
            user.AvatarKey = newKey;
            user.UpdatedAt = DateTime.Now;

            try
            {
                await persistUserAsync();
            }
            catch
            {
                user.AvatarKey = oldKey;
                user.UpdatedAt = oldUpdatedAt;
                await TryDeleteKeysQuietlyAsync(r2Storage, newKey);
                return model_Result<string>.Fail("Không thể lưu ảnh đại diện vào hệ thống. Ảnh đại diện cũ vẫn được giữ nguyên.");
            }

            MemoryCache.Default.Set(
                AvatarCacheKey(newKey),
                new AvatarFileResult
                {
                    Content = processed.Data.Content,
                    ContentType = processed.Data.ContentType
                },
                DateTimeOffset.UtcNow.AddMinutes(15));

            if (!string.IsNullOrWhiteSpace(oldKey) && !string.Equals(oldKey, newKey, StringComparison.Ordinal))
            {
                MemoryCache.Default.Remove(AvatarCacheKey(oldKey));
                await TryDeleteKeysQuietlyAsync(r2Storage, oldKey);
            }

            return model_Result<string>.Success(newKey, "Cập nhật ảnh đại diện thành công.");
        }

        public static async Task<model_Result<bool>> RemoveAvatarCoreAsync(
            AppUser user,
            IR2StorageService r2Storage,
            Func<Task> persistUserAsync)
        {
            if (user == null || !user.IsActive || user.Role != UserRole.Student)
            {
                return model_Result<bool>.Fail("Chỉ học sinh đang hoạt động mới được gỡ ảnh đại diện.");
            }

            string oldKey = user.AvatarKey;
            if (string.IsNullOrWhiteSpace(oldKey))
            {
                return model_Result<bool>.Success(true, "Đã trở về ảnh đại diện mặc định.");
            }

            DateTime? oldUpdatedAt = user.UpdatedAt;
            user.AvatarKey = null;
            user.UpdatedAt = DateTime.Now;

            try
            {
                await persistUserAsync();
            }
            catch
            {
                user.AvatarKey = oldKey;
                user.UpdatedAt = oldUpdatedAt;
                return model_Result<bool>.Fail("Không thể gỡ ảnh đại diện lúc này. Vui lòng thử lại.");
            }

            MemoryCache.Default.Remove(AvatarCacheKey(oldKey));
            await TryDeleteKeysQuietlyAsync(r2Storage, oldKey);
            return model_Result<bool>.Success(true, "Đã gỡ ảnh đại diện về chữ cái đầu.");
        }

        private static async Task TryDeleteKeysQuietlyAsync(IR2StorageService r2Storage, string key)
        {
            if (r2Storage == null || string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            try
            {
                await r2Storage.DeleteFilesAsync(new List<string> { key });
            }
            catch
            {
                // Bỏ qua lỗi dọn dẹp ảnh cũ để không ảnh hưởng giao dịch đã thành công
            }
        }
    }

    public class StudentProfileService : IStudentProfileService
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAuthVerificationService _verificationService;
        private readonly Func<IR2StorageService> _r2Factory;

        public StudentProfileService(
            ItExamDbContext db,
            ISessionHelper sessionHelper,
            IAuthVerificationService verificationService,
            IR2StorageService r2Storage = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _sessionHelper = sessionHelper ?? throw new ArgumentNullException(nameof(sessionHelper));
            _verificationService = verificationService ?? throw new ArgumentNullException(nameof(verificationService));
            _r2Factory = r2Storage != null
                ? (Func<IR2StorageService>)(() => r2Storage)
                : () => R2UploadService.Instance;
        }

        public async Task<model_Result<StudentProfileViewModel>> GetProfileAsync()
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<StudentProfileViewModel>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            if (!sessionCheck.Data.IsStudent)
            {
                return model_Result<StudentProfileViewModel>.Fail("Trang hồ sơ này chỉ dành cho học sinh.");
            }

            var user = await _db.Users
                .Include(u => u.School)
                .Include(u => u.SchoolClass)
                .Include(u => u.UserLogins)
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);

            if (!StudentProfileRules.CanOwnProfile(user, sessionCheck.Data))
            {
                return model_Result<StudentProfileViewModel>.Fail("Không tìm thấy hồ sơ học sinh.");
            }

            var googleLogin = user.UserLogins
                .FirstOrDefault(l => l.Provider == AuthProviderType.Google);

            var vm = new StudentProfileViewModel
            {
                FullName = user.FullName,
                Username = user.Username,
                Email = user.Email,
                SchoolName = user.School?.SchoolName,
                ClassName = user.SchoolClass?.ClassName,
                Grade = user.SchoolClass?.Grade,
                HasLocalPassword = !string.IsNullOrWhiteSpace(user.PasswordHash),
                IsGoogleLinked = googleLogin != null,
                LinkedGoogleEmail = googleLogin?.ProviderEmail,
                HasAvatar = !string.IsNullOrWhiteSpace(user.AvatarKey),
                AvatarVersion = StudentProfileRules.AvatarVersionFor(user.AvatarKey),
                AvatarInitials = AvatarImageProcessor.GetInitials(user.FullName, user.Username)
            };

            return model_Result<StudentProfileViewModel>.Success(vm);
        }

        public async Task<model_Result<string>> UploadAvatarAsync(byte[] rawBytes)
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<string>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            if (!sessionCheck.Data.IsStudent)
            {
                return model_Result<string>.Fail("Chỉ học sinh mới có thể thay đổi ảnh đại diện tại đây.");
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);
            if (!StudentProfileRules.CanOwnProfile(user, sessionCheck.Data))
            {
                return model_Result<string>.Fail("Không tìm thấy tài khoản học sinh hợp lệ.");
            }

            IR2StorageService r2;
            try
            {
                r2 = _r2Factory();
            }
            catch
            {
                return model_Result<string>.Fail("Dịch vụ lưu trữ ảnh Cloudflare R2 chưa sẵn sàng. Ảnh cũ vẫn được giữ nguyên.");
            }

            var result = await StudentProfileRules.ReplaceAvatarCoreAsync(
                user,
                rawBytes,
                r2,
                () => _db.SaveChangesAsync());

            if (!result.IsSuccess)
            {
                return result;
            }

            var session = sessionCheck.Data;
            session.AvatarKey = user.AvatarKey;
            _sessionHelper.SetSession(session);

            return model_Result<string>.Success(
                StudentProfileRules.AvatarVersionFor(user.AvatarKey),
                result.Message);
        }

        public async Task<model_Result<bool>> RemoveAvatarAsync()
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            if (!sessionCheck.Data.IsStudent)
            {
                return model_Result<bool>.Fail("Chỉ học sinh mới có thể gỡ ảnh đại diện tại đây.");
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);
            if (!StudentProfileRules.CanOwnProfile(user, sessionCheck.Data))
            {
                return model_Result<bool>.Fail("Không tìm thấy tài khoản học sinh hợp lệ.");
            }

            IR2StorageService r2 = null;
            try
            {
                r2 = _r2Factory();
            }
            catch
            {
                // Vẫn cho phép gỡ khỏi hồ sơ ngay cả khi R2 tạm thời không cấu hình
            }

            var result = await StudentProfileRules.RemoveAvatarCoreAsync(
                user,
                r2,
                () => _db.SaveChangesAsync());

            if (!result.IsSuccess)
            {
                return result;
            }

            var session = sessionCheck.Data;
            session.AvatarKey = null;
            _sessionHelper.SetSession(session);

            return result;
        }

        public async Task<model_Result<AvatarFileResult>> GetMyAvatarAsync(string expectedVersion = null)
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<AvatarFileResult>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            if (!sessionCheck.Data.IsStudent)
            {
                return model_Result<AvatarFileResult>.Fail("Không có quyền truy cập ảnh đại diện.");
            }

            var user = await _db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);

            if (!StudentProfileRules.CanOwnProfile(user, sessionCheck.Data) ||
                !StudentProfileRules.IsAllowedAvatarVersion(user.AvatarKey, expectedVersion))
            {
                return model_Result<AvatarFileResult>.Fail("Không tìm thấy ảnh đại diện.");
            }

            string cacheKey = StudentProfileRules.AvatarCacheKey(user.AvatarKey);
            var cached = MemoryCache.Default.Get(cacheKey) as AvatarFileResult;
            if (cached != null && cached.Content != null && cached.Content.Length > 0)
            {
                return model_Result<AvatarFileResult>.Success(cached);
            }

            try
            {
                var downloaded = await _r2Factory().DownloadFileFromR2WithMetadata(user.AvatarKey);
                if (downloaded == null || downloaded.FileContent == null || downloaded.FileContent.Length == 0)
                {
                    return model_Result<AvatarFileResult>.Fail("Không tìm thấy ảnh đại diện.");
                }

                string contentType = string.Equals(downloaded.ContentType, "image/png", StringComparison.OrdinalIgnoreCase)
                    ? "image/png"
                    : "image/jpeg";

                var fileResult = new AvatarFileResult
                {
                    Content = downloaded.FileContent,
                    ContentType = contentType
                };

                MemoryCache.Default.Set(cacheKey, fileResult, DateTimeOffset.UtcNow.AddMinutes(15));
                return model_Result<AvatarFileResult>.Success(fileResult);
            }
            catch
            {
                return model_Result<AvatarFileResult>.Fail("Không thể tải ảnh đại diện.");
            }
        }
    }
}
