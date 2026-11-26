using System;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Giao diện điều phối toàn bộ nghiệp vụ Đăng nhập Local, Đăng nhập/Tự sinh tài khoản Google,
    /// Liên kết 2 chiều và Hoàn thiện hồ sơ Trường/Lớp.
    /// </summary>
    public interface IAccountOrchestratorService
    {
        Task<model_Result<UserSessionModel>> SignInLocalAsync(LoginViewModel model);
        Task<model_Result<UserSessionModel>> RegisterLocalStudentAsync(RegisterViewModel model);
        Task<model_Result<UserSessionModel>> SignInOrProvisionGoogleAsync(string googleIdToken);
        Task<model_Result<bool>> LinkGoogleToCurrentAccountAsync(string googleIdToken);
        Task<model_Result<bool>> SetLocalPasswordAsync(SetLocalPasswordViewModel model);
        Task<model_Result<bool>> ChangeLocalPasswordAsync(ChangePasswordViewModel model);
        Task<model_Result<UserSessionModel>> CompleteStudentProfileAsync(CompleteProfileViewModel model);
        Task<model_Result<bool>> ActivateImportedAccountAsync(ActivateAccountViewModel model);
        void SignOut();
    }

    public class AccountOrchestratorService : IAccountOrchestratorService
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAuthProviderFactory _authProviderFactory;
        private readonly IAuthVerificationService _verificationService;

        public AccountOrchestratorService(
            ItExamDbContext db,
            ISessionHelper sessionHelper,
            IAuthProviderFactory authProviderFactory,
            IAuthVerificationService verificationService)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _sessionHelper = sessionHelper ?? throw new ArgumentNullException(nameof(sessionHelper));
            _authProviderFactory = authProviderFactory ?? throw new ArgumentNullException(nameof(authProviderFactory));
            _verificationService = verificationService ?? throw new ArgumentNullException(nameof(verificationService));
        }

        // =====================================================================
        // 1. ĐĂNG NHẬP BẰNG TÀI KHOẢN HỆ THỐNG (LOCAL)
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> SignInLocalAsync(LoginViewModel model)
        {
            var provider = _authProviderFactory.GetProvider(AuthProviderType.Local);
            var verifyInput = await provider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                UsernameOrEmail = model?.UsernameOrEmail,
                Password = model?.Password
            });

            if (!verifyInput.IsSuccess)
            {
                return model_Result<UserSessionModel>.Fail(verifyInput.Message);
            }

            string identifier = verifyInput.Data.ProviderKey.ToLowerInvariant();

            var user = await _db.Users
                .Include(u => u.School)
                .Include(u => u.SchoolClass)
                .FirstOrDefaultAsync(u => u.Username.ToLower() == identifier || u.Email.ToLower() == identifier);

            if (user == null)
            {
                return model_Result<UserSessionModel>.Fail("Tài khoản hoặc mật khẩu không chính xác.");
            }

            if (!user.IsActive)
            {
                return model_Result<UserSessionModel>.Fail("Tài khoản của bạn đã bị khóa. Vui lòng liên hệ Giáo viên hoặc Quản trị viên.");
            }

            if (string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                return model_Result<UserSessionModel>.Fail("Tài khoản này được tạo qua Google và chưa thiết lập mật khẩu. Vui lòng chọn 'Đăng nhập bằng Google'.");
            }

            if (!PasswordHasherHelper.VerifyPassword(verifyInput.Data.RawPassword, user.PasswordHash))
            {
                return model_Result<UserSessionModel>.Fail("Tài khoản hoặc mật khẩu không chính xác.");
            }

            if (AccountActivation.RequiresActivation(user))
            {
                return model_Result<UserSessionModel>.Fail(AccountActivation.NotActivatedMessage);
            }

            // Làm mới SecurityStamp mỗi lần đăng nhập để chống dùng chung tài khoản thi hộ trên nhiều máy
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            var sessionModel = BuildAndStoreSession(user, AuthProviderType.Local);
            return model_Result<UserSessionModel>.Success(sessionModel, "Đăng nhập thành công.");
        }

        // =====================================================================
        // 2. HỌC SINH ĐĂNG KÝ TÀI KHOẢN TRÊN FRONTEND
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> RegisterLocalStudentAsync(RegisterViewModel model)
        {
            if (model == null)
            {
                return model_Result<UserSessionModel>.Fail("Dữ liệu đăng ký không hợp lệ.");
            }

            string cleanUsername = model.Username.Trim();
            string cleanEmail = model.Email.Trim().ToLowerInvariant();

            bool usernameExists = await _db.Users.AnyAsync(u => u.Username.ToLower() == cleanUsername.ToLower());
            if (usernameExists)
            {
                return model_Result<UserSessionModel>.Fail("Tên đăng nhập này đã được sử dụng.");
            }

            bool emailExists = await _db.Users.AnyAsync(u => u.Email.ToLower() == cleanEmail);
            if (emailExists)
            {
                return model_Result<UserSessionModel>.Fail("Địa chỉ Email này đã tồn tại trong hệ thống. Bạn có thể đăng nhập hoặc dùng Google.");
            }

            // Kiểm tra Lớp học có thuộc Trường học đã chọn hay không
            var targetClass = await _db.Classes
                .Include(c => c.School)
                .FirstOrDefaultAsync(c => c.Id == model.ClassId && c.SchoolId == model.SchoolId && c.IsActive);

            if (targetClass == null || !targetClass.School.IsActive)
            {
                return model_Result<UserSessionModel>.Fail("Trường học hoặc Lớp học đã chọn không hợp lệ.");
            }

            var newUser = new AppUser
            {
                Username = cleanUsername,
                PasswordHash = PasswordHasherHelper.HashPassword(model.Password),
                FullName = model.FullName.Trim(),
                Email = cleanEmail,
                Role = UserRole.Student,
                SchoolId = targetClass.SchoolId,
                ClassId = targetClass.Id,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            _db.Users.Add(newUser);
            await _db.SaveChangesAsync();

            // Gán đối tượng điều hướng để tạo Session ngay lập tức
            newUser.School = targetClass.School;
            newUser.SchoolClass = targetClass;

            var sessionModel = BuildAndStoreSession(newUser, AuthProviderType.Local);
            return model_Result<UserSessionModel>.Success(sessionModel, "Đăng ký tài khoản học sinh thành công.");
        }

        // =====================================================================
        // 3. ĐĂNG NHẬP BẰNG GOOGLE (TỰ ĐỘNG LIÊN KẾT HOẶC TỰ SINH RECORD MỚI)
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> SignInOrProvisionGoogleAsync(string googleIdToken)
        {
            var googleProvider = _authProviderFactory.GetProvider(AuthProviderType.Google);
            var verifyResult = await googleProvider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                GoogleIdToken = googleIdToken
            });

            if (!verifyResult.IsSuccess)
            {
                return model_Result<UserSessionModel>.Fail(verifyResult.Message);
            }

            AuthIdentityResult googleIdentity = verifyResult.Data;

            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    // Bước 1: Tìm trong bảng UserLogins xem tài khoản Google này đã từng liên kết chưa
                    var existingLogin = await _db.UserLogins
                        .Include(l => l.User.School)
                        .Include(l => l.User.SchoolClass)
                        .FirstOrDefaultAsync(l =>
                            l.Provider == AuthProviderType.Google &&
                            l.ProviderKey == googleIdentity.ProviderKey);

                    AppUser targetUser = existingLogin?.User;

                    // Bước 2: Nếu chưa có trong UserLogins, kiểm tra xem có tài khoản Local nào trùng Email không
                    if (targetUser == null)
                    {
                        targetUser = await _db.Users
                            .Include(u => u.School)
                            .Include(u => u.SchoolClass)
                            .FirstOrDefaultAsync(u => u.Email.ToLower() == googleIdentity.Email);

                        if (targetUser != null)
                        {
                            if (AccountActivation.RequiresActivation(targetUser))
                            {
                                return model_Result<UserSessionModel>.Fail(AccountActivation.NotActivatedMessage);
                            }

                            if (await GoogleLinksForUser(_db.UserLogins, targetUser.Id).AnyAsync())
                            {
                                return model_Result<UserSessionModel>.Fail("Địa chỉ này đã thuộc tài khoản ITExam có liên kết Google khác. Hãy đăng nhập bằng tài khoản đã liên kết.");
                            }

                            // Tự động gắn kết tài khoản Google vào tài khoản Local có cùng Email
                            var newLink = new UserLogin
                            {
                                UserId = targetUser.Id,
                                Provider = AuthProviderType.Google,
                                ProviderKey = googleIdentity.ProviderKey,
                                ProviderEmail = googleIdentity.Email,
                                LinkedAt = DateTime.Now
                            };
                            _db.UserLogins.Add(newLink);
                        }
                    }

                    // Bước 3: Nếu hoàn toàn mới -> Tự động phát sinh 1 record trong bảng Users + UserLogins
                    if (targetUser == null)
                    {
                        string generatedUsername = await GenerateUniqueUsernameFromEmailAsync(googleIdentity.Email);

                        targetUser = new AppUser
                        {
                            Username = generatedUsername,
                            PasswordHash = null, // Chưa có mật khẩu Local
                            FullName = googleIdentity.FullName,
                            Email = googleIdentity.Email,
                            Role = UserRole.Student, // Mặc định là Học sinh
                            SchoolId = null,         // Sẽ cập nhật ở bước Hoàn thiện hồ sơ
                            ClassId = null,
                            SecurityStamp = Guid.NewGuid().ToString("N"),
                            IsActive = true,
                            CreatedAt = DateTime.Now
                        };

                        _db.Users.Add(targetUser);
                        await _db.SaveChangesAsync();

                        var newLink = new UserLogin
                        {
                            UserId = targetUser.Id,
                            Provider = AuthProviderType.Google,
                            ProviderKey = googleIdentity.ProviderKey,
                            ProviderEmail = googleIdentity.Email,
                            LinkedAt = DateTime.Now
                        };
                        _db.UserLogins.Add(newLink);
                    }
                    else
                    {
                        if (!targetUser.IsActive)
                        {
                            transaction.Rollback();
                            return model_Result<UserSessionModel>.Fail("Tài khoản của bạn đã bị khóa.");
                        }

                        targetUser.SecurityStamp = Guid.NewGuid().ToString("N");
                        targetUser.UpdatedAt = DateTime.Now;
                    }

                    if (existingLogin != null)
                    {
                        existingLogin.ProviderEmail = googleIdentity.Email;
                    }

                    await _db.SaveChangesAsync();
                    transaction.Commit();

                    var sessionModel = BuildAndStoreSession(targetUser, AuthProviderType.Google,
                        googleIdentity.ProviderKey, googleIdentity.Email);
                    return model_Result<UserSessionModel>.Success(sessionModel, "Đăng nhập bằng Google thành công.");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<UserSessionModel>.Fail($"Lỗi hệ thống khi xử lý đăng nhập Google: {ex.Message}");
                }
            }
        }

        // =====================================================================
        // 4. LIÊN KẾT TÀI KHOẢN GOOGLE CHO NGƯỜI DÙNG ĐANG ĐĂNG NHẬP LOCAL
        // =====================================================================
        public async Task<model_Result<bool>> LinkGoogleToCurrentAccountAsync(string googleIdToken)
        {
            // Kiểm tra lại phiên đăng nhập hiện tại với Database trước khi ghi
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            var googleProvider = _authProviderFactory.GetProvider(AuthProviderType.Google);
            var verifyResult = await googleProvider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                GoogleIdToken = googleIdToken
            });

            if (!verifyResult.IsSuccess)
            {
                return model_Result<bool>.Fail(verifyResult.Message);
            }

            AuthIdentityResult googleIdentity = verifyResult.Data;
            int currentUserId = sessionCheck.Data.UserId;

            // Kiểm tra xem tài khoản Google này đã gắn với một User khác chưa
            var existingGoogleLink = await _db.UserLogins
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Provider == AuthProviderType.Google && l.ProviderKey == googleIdentity.ProviderKey);

            if (existingGoogleLink != null)
            {
                if (existingGoogleLink.UserId == currentUserId)
                {
                    return model_Result<bool>.Success(true, "Tài khoản Google này đã được liên kết với tài khoản của bạn.");
                }
                return model_Result<bool>.Fail("Tài khoản Google này đã được liên kết với một tài khoản khác trong hệ thống.");
            }

            var newLogin = new UserLogin
            {
                UserId = currentUserId,
                Provider = AuthProviderType.Google,
                ProviderKey = googleIdentity.ProviderKey,
                ProviderEmail = googleIdentity.Email,
                LinkedAt = DateTime.Now
            };

            _db.UserLogins.Add(newLogin);
            await _db.SaveChangesAsync();

            return model_Result<bool>.Success(true, "Liên kết tài khoản Google thành công! Từ nay bạn có thể dùng cả 2 cách để đăng nhập.");
        }

        // =====================================================================
        // 5. ĐẶT MẬT KHẨU LOCAL CHO TÀI KHOẢN TẠO TỪ GOOGLE
        // =====================================================================
        public async Task<model_Result<bool>> ActivateImportedAccountAsync(ActivateAccountViewModel model)
        {
            const string invalid = "Tên đăng nhập hoặc mã kích hoạt không đúng, hoặc tài khoản đã được kích hoạt.";
            string username = (model?.Username ?? string.Empty).Trim().ToLower();
            if (username.Length == 0)
            {
                return model_Result<bool>.Fail(invalid);
            }

            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username.ToLower() == username);
            string pendingCodeHash = user?.ActivationCodeHash;
            if (!AccountActivation.TryActivate(user, model.ActivationCode, model.NewPassword))
            {
                return model_Result<bool>.Fail(invalid);
            }

            // Chỉ request đầu tiên khớp mã còn hiệu lực được ghi; request đồng thời dùng lại mã sẽ cập nhật 0 dòng.
            int changed = await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Users SET PasswordHash = @p0, ActivationCodeHash = NULL, SecurityStamp = @p1, UpdatedAt = @p2 " +
                "WHERE Id = @p3 AND ActivationCodeHash = @p4 AND IsActive = 1",
                user.PasswordHash, user.SecurityStamp, user.UpdatedAt, user.Id, pendingCodeHash);
            if (changed != 1)
            {
                return model_Result<bool>.Fail(invalid);
            }
            return model_Result<bool>.Success(true, "Kích hoạt thành công! Hãy đăng nhập bằng tên đăng nhập và mật khẩu mới.");
        }

        public async Task<model_Result<bool>> SetLocalPasswordAsync(SetLocalPasswordViewModel model)
        {
            if (model == null || string.IsNullOrWhiteSpace(model.NewPassword) || model.NewPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(model.NewPassword, model.ConfirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);
            if (user == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy thông tin người dùng.");
            }

            if (!string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                return model_Result<bool>.Fail("Tài khoản đã có mật khẩu ITExam. Vui lòng dùng mục Đổi mật khẩu.");
            }

            user.PasswordHash = PasswordHasherHelper.HashPassword(model.NewPassword);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;

            await _db.SaveChangesAsync();

            // Cập nhật lại SecurityStamp mới vào Session hiện tại để không làm văng người dùng
            var updatedSession = sessionCheck.Data;
            updatedSession.SecurityStamp = user.SecurityStamp;
            _sessionHelper.SetSession(updatedSession);

            return model_Result<bool>.Success(true, "Thiết lập mật khẩu thành công! Bạn có thể đăng nhập bằng Tên đăng nhập/Email và mật khẩu này.");
        }

        public async Task<model_Result<bool>> ChangeLocalPasswordAsync(ChangePasswordViewModel model)
        {
            if (model == null || string.IsNullOrWhiteSpace(model.CurrentPassword))
            {
                return model_Result<bool>.Fail("Vui lòng nhập mật khẩu hiện tại.");
            }

            if (string.IsNullOrWhiteSpace(model.NewPassword) || model.NewPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(model.NewPassword, model.ConfirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);
            if (user == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy thông tin người dùng.");
            }

            var ruleResult = StudentProfileRules.ApplyLocalPasswordChange(user, model.CurrentPassword, model.NewPassword, model.ConfirmPassword);
            if (!ruleResult.IsSuccess)
            {
                return ruleResult;
            }

            await _db.SaveChangesAsync();

            var updatedSession = sessionCheck.Data;
            updatedSession.SecurityStamp = user.SecurityStamp;
            _sessionHelper.SetSession(updatedSession);

            return model_Result<bool>.Success(true, "Đổi mật khẩu thành công.");
        }

        // =====================================================================
        // 6. CẬP NHẬT TRƯỜNG & LỚP CHO HỌC SINH ĐĂNG NHẬP GOOGLE LẦN ĐẦU
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> CompleteStudentProfileAsync(CompleteProfileViewModel model)
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<UserSessionModel>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            var targetClass = await _db.Classes
                .Include(c => c.School)
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == model.ClassId && c.SchoolId == model.SchoolId && c.IsActive);

            if (targetClass == null || !targetClass.School.IsActive)
            {
                return model_Result<UserSessionModel>.Fail("Trường học hoặc Lớp học đã chọn không tồn tại.");
            }

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == sessionCheck.Data.UserId);
            if (user == null)
            {
                return model_Result<UserSessionModel>.Fail("Không tìm thấy tài khoản.");
            }

            user.FullName = model.FullName.Trim();
            user.SchoolId = targetClass.SchoolId;
            user.ClassId = targetClass.Id;
            user.UpdatedAt = DateTime.Now;

            await _db.SaveChangesAsync();

            user.School = targetClass.School;
            user.SchoolClass = targetClass;

            var updatedSession = BuildAndStoreSession(user, sessionCheck.Data.AuthProvider,
                sessionCheck.Data.VerifiedGoogleSubject, sessionCheck.Data.VerifiedGoogleEmail);
            return model_Result<UserSessionModel>.Success(updatedSession, "Hoàn tất thông tin Trường và Lớp học thành công.");
        }

        public void SignOut()
        {
            _sessionHelper.ClearSession();
        }

        #region --- Các hàm phụ trợ nội bộ ---
        internal static IQueryable<UserLogin> GoogleLinksForUser(IQueryable<UserLogin> links, int userId)
        {
            return links.Where(l => l.UserId == userId && l.Provider == AuthProviderType.Google);
        }

        private UserSessionModel BuildAndStoreSession(AppUser user, AuthProviderType authProvider,
            string verifiedGoogleSubject = null, string verifiedGoogleEmail = null)
        {
            bool profileCompleted = (user.Role != UserRole.Student) ||
                                    (user.SchoolId.HasValue && user.ClassId.HasValue && user.SchoolClass != null);

            var sessionModel = new UserSessionModel
            {
                UserId = user.Id,
                Username = user.Username,
                FullName = user.FullName,
                Email = user.Email,
                Role = user.Role,
                SchoolId = user.SchoolId,
                SchoolName = user.School?.SchoolName,
                ClassId = user.ClassId,
                ClassName = user.SchoolClass?.ClassName,
                Grade = user.SchoolClass?.Grade,
                AuthProvider = authProvider,
                VerifiedGoogleSubject = verifiedGoogleSubject,
                VerifiedGoogleEmail = verifiedGoogleEmail,
                SecurityStamp = user.SecurityStamp,
                AvatarKey = user.AvatarKey,
                IsProfileCompleted = profileCompleted,
                LastVerifiedAt = DateTime.Now
            };

            _sessionHelper.SetSession(sessionModel);
            return sessionModel;
        }

        private async Task<string> GenerateUniqueUsernameFromEmailAsync(string email)
        {
            string prefix = email.Split('@')[0].ToLowerInvariant();
            string candidate = prefix;
            int suffix = 1;

            while (await _db.Users.AnyAsync(u => u.Username.ToLower() == candidate))
            {
                candidate = $"{prefix}_{suffix}";
                suffix++;
            }

            return candidate;
        }
        #endregion
    }
}