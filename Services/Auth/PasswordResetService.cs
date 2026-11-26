using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Email;

namespace itexam_v2.Services.Auth
{
    public interface IPasswordResetService
    {
        Task<model_Result<string>> RequestResetCodeAsync(string email, Func<PasswordResetEmailViewModel, string> renderEmailHtml);
        Task<model_Result<string>> VerifyResetCodeAsync(string email, string verificationCode);
        Task<model_Result<PasswordResetSessionInfo>> ValidateResetSessionAsync(string resetSessionToken);
        Task<model_Result<bool>> CompletePasswordResetAsync(string resetSessionToken, string newPassword, string confirmPassword);
    }

    public class PasswordResetSessionInfo
    {
        public int UserId { get; set; }
        public string Username { get; set; }
        public string VerifiedEmail { get; set; }
    }

    /// <summary>
    /// Các quy tắc thuần cho tính năng khôi phục mật khẩu qua email Google đã xác minh
    /// (tách biệt khỏi DbContext để kiểm thử đơn vị toàn diện).
    /// </summary>
    public static class PasswordResetRules
    {
        public const int CodeLength = 6;
        public const int CodeExpiryMinutes = 10;
        public const int ResetSessionExpiryMinutes = 15;
        public const int ResendCooldownSeconds = 60;
        public const int MaxFailedAttempts = 5;
        public const string GenericResetRequestedMessage =
            "Nếu email này trùng khớp với tài khoản đã liên kết Google trên hệ thống, mã xác minh 6 chữ số đã được gửi tới hộp thư của bạn (kể cả mục Spam).";

        public static string NormalizeEmail(string email)
        {
            return (email ?? string.Empty).Trim().ToLowerInvariant();
        }

        public static string NormalizeCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return string.Empty;
            return new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        }

        public static string GenerateVerificationCode()
        {
            // Tạo số ngẫu nhiên an toàn mật mã trong [0, 999999] không bị lệch modulo
            const uint maxExclusive = 1000000u;
            const uint limit = uint.MaxValue - (uint.MaxValue % maxExclusive);

            byte[] buffer = new byte[4];
            using (var rng = new RNGCryptoServiceProvider())
            {
                while (true)
                {
                    rng.GetBytes(buffer);
                    uint value = BitConverter.ToUInt32(buffer, 0);
                    if (value < limit)
                    {
                        return (value % maxExclusive).ToString("D6");
                    }
                }
            }
        }

        public static string GenerateResetSessionToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            return GoogleWorkspaceEmailService.ToBase64Url(bytes);
        }

        public static string ComputeFlowBinding(string resetSessionToken, int userId)
        {
            return ComputeSha256Hex((resetSessionToken ?? string.Empty) + "|" + userId);
        }

        public static bool IsFlowBindingValid(string resetSessionToken, int userId, string submittedBinding)
        {
            if (string.IsNullOrWhiteSpace(resetSessionToken) || string.IsNullOrWhiteSpace(submittedBinding))
            {
                return false;
            }
            return FixedTimeEquals(ComputeFlowBinding(resetSessionToken, userId), submittedBinding.Trim());
        }

        public static string ComputeSha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            byte[] left = Encoding.UTF8.GetBytes(a);
            byte[] right = Encoding.UTF8.GetBytes(b);
            if (left.Length != right.Length) return false;

            int diff = 0;
            for (int i = 0; i < left.Length; i++)
            {
                diff |= left[i] ^ right[i];
            }
            return diff == 0;
        }

        /// <summary>
        /// Chỉ cho phép tài khoản đang hoạt động, đã liên kết Google và khớp chính xác email Google đã xác minh trong DB.
        /// </summary>
        public static AppUser FindEligibleGoogleVerifiedUser(IEnumerable<AppUser> users, string email, out string verifiedGoogleEmail)
        {
            verifiedGoogleEmail = null;
            string normalized = NormalizeEmail(email);
            if (string.IsNullOrWhiteSpace(normalized) || users == null)
            {
                return null;
            }

            foreach (var user in users)
            {
                if (user == null || !user.IsActive || user.UserLogins == null)
                {
                    continue;
                }

                var googleLogin = user.UserLogins.FirstOrDefault(l => l.Provider == AuthProviderType.Google);
                if (googleLogin == null || string.IsNullOrWhiteSpace(googleLogin.ProviderEmail))
                {
                    continue;
                }

                string authoritativeEmail = NormalizeEmail(googleLogin.ProviderEmail);
                if (!string.IsNullOrWhiteSpace(authoritativeEmail) &&
                    string.Equals(authoritativeEmail, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    verifiedGoogleEmail = authoritativeEmail;
                    return user;
                }
            }

            return null;
        }

        public static bool IsWithinResendCooldown(DateTime? lastCreatedAtUtc, DateTime utcNow, out int waitSeconds)
        {
            waitSeconds = 0;
            if (!lastCreatedAtUtc.HasValue) return false;

            double elapsed = (utcNow - lastCreatedAtUtc.Value).TotalSeconds;
            if (elapsed >= ResendCooldownSeconds) return false;

            waitSeconds = Math.Max(1, (int)Math.Ceiling(ResendCooldownSeconds - elapsed));
            return true;
        }

        public static model_Result<bool> EvaluateVerificationCode(
            PasswordResetToken token,
            string submittedCode,
            DateTime utcNow)
        {
            if (token == null || token.IsRevoked || token.UsedAtUtc.HasValue)
            {
                return model_Result<bool>.Fail("Mã xác minh không hợp lệ hoặc đã được sử dụng. Vui lòng yêu cầu mã mới.");
            }

            if (utcNow > token.ExpiresAtUtc)
            {
                token.IsRevoked = true;
                return model_Result<bool>.Fail("Mã xác minh đã hết hạn. Vui lòng yêu cầu gửi lại mã mới.");
            }

            if (token.FailedAttempts >= MaxFailedAttempts)
            {
                token.IsRevoked = true;
                return model_Result<bool>.Fail("Bạn đã nhập sai mã quá số lần quy định. Vui lòng yêu cầu gửi lại mã mới.");
            }

            string normalizedCode = NormalizeCode(submittedCode);
            if (normalizedCode.Length != CodeLength || !normalizedCode.All(char.IsDigit))
            {
                token.FailedAttempts++;
                if (token.FailedAttempts >= MaxFailedAttempts)
                {
                    token.IsRevoked = true;
                    return model_Result<bool>.Fail("Bạn đã nhập sai mã quá số lần quy định. Vui lòng yêu cầu gửi lại mã mới.");
                }
                return model_Result<bool>.Fail("Mã xác minh phải gồm đúng 6 chữ số.");
            }

            string submittedHash = ComputeSha256Hex(normalizedCode);
            if (!FixedTimeEquals(token.CodeHash, submittedHash))
            {
                token.FailedAttempts++;
                if (token.FailedAttempts >= MaxFailedAttempts)
                {
                    token.IsRevoked = true;
                    return model_Result<bool>.Fail("Bạn đã nhập sai mã quá số lần quy định. Vui lòng yêu cầu gửi lại mã mới.");
                }

                int remaining = MaxFailedAttempts - token.FailedAttempts;
                return model_Result<bool>.Fail(
                    string.Format("Mã xác minh không đúng. Bạn còn {0} lần thử.", remaining));
            }

            return model_Result<bool>.Success(true);
        }

        public static model_Result<bool> EvaluateResetSession(
            PasswordResetToken token,
            string submittedSessionToken,
            DateTime utcNow)
        {
            if (token == null || token.IsRevoked || token.UsedAtUtc.HasValue)
            {
                return model_Result<bool>.Fail("Phiên đặt lại mật khẩu không hợp lệ hoặc đã được sử dụng.");
            }

            if (!token.VerifiedAtUtc.HasValue || string.IsNullOrWhiteSpace(token.ResetSessionTokenHash))
            {
                return model_Result<bool>.Fail("Bạn cần xác minh mã gửi qua email trước khi đặt lại mật khẩu.");
            }

            if (!token.ResetSessionExpiresAtUtc.HasValue || utcNow > token.ResetSessionExpiresAtUtc.Value)
            {
                token.IsRevoked = true;
                return model_Result<bool>.Fail("Phiên đặt lại mật khẩu đã hết hạn. Vui lòng thực hiện lại từ bước nhập email.");
            }

            if (string.IsNullOrWhiteSpace(submittedSessionToken))
            {
                return model_Result<bool>.Fail("Phiên đặt lại mật khẩu không hợp lệ.");
            }

            string submittedHash = ComputeSha256Hex(submittedSessionToken);
            if (!FixedTimeEquals(token.ResetSessionTokenHash, submittedHash))
            {
                return model_Result<bool>.Fail("Phiên đặt lại mật khẩu không khớp. Vui lòng xác minh lại.");
            }

            return model_Result<bool>.Success(true);
        }

        public static model_Result<bool> ApplyPasswordReset(
            AppUser user,
            PasswordResetToken token,
            string newPassword,
            string confirmPassword,
            DateTime utcNow)
        {
            if (user == null || !user.IsActive)
            {
                return model_Result<bool>.Fail("Tài khoản không tồn tại hoặc đã bị vô hiệu hóa.");
            }

            if (user.UserLogins == null || !user.UserLogins.Any(l => l.Provider == AuthProviderType.Google))
            {
                return model_Result<bool>.Fail("Chỉ tài khoản đã liên kết Google mới được phép tự đặt lại mật khẩu.");
            }

            var strength = PasswordStrengthPolicy.Validate(newPassword);
            if (!strength.IsValid)
            {
                return model_Result<bool>.Fail(strength.Errors.First());
            }

            if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            user.PasswordHash = PasswordHasherHelper.HashPassword(newPassword);
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
            token.UsedAtUtc = utcNow;
            token.IsRevoked = true;

            return model_Result<bool>.Success(true, "Đặt lại mật khẩu thành công.");
        }
    }

    public class PasswordResetService : IPasswordResetService
    {
        private readonly ItExamDbContext _db;
        private readonly IEmailSenderService _emailSender;

        public PasswordResetService(ItExamDbContext db, IEmailSenderService emailSender)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _emailSender = emailSender ?? throw new ArgumentNullException(nameof(emailSender));
        }

        public async Task<model_Result<string>> RequestResetCodeAsync(
            string email,
            Func<PasswordResetEmailViewModel, string> renderEmailHtml)
        {
            if (renderEmailHtml == null) throw new ArgumentNullException(nameof(renderEmailHtml));

            string normalizedEmail = PasswordResetRules.NormalizeEmail(email);
            if (string.IsNullOrWhiteSpace(normalizedEmail) || !normalizedEmail.Contains("@"))
            {
                return model_Result<string>.Fail("Vui lòng nhập địa chỉ email hợp lệ.");
            }

            // Chỉ tìm các tài khoản đang hoạt động đã liên kết Google và khớp chính xác ProviderEmail đã xác minh trong DB
            var candidateUsers = await _db.Users
                .Include(u => u.UserLogins)
                .Where(u => u.IsActive &&
                            u.UserLogins.Any(l =>
                                l.Provider == AuthProviderType.Google &&
                                l.ProviderEmail != null &&
                                l.ProviderEmail.ToLower() == normalizedEmail))
                .ToListAsync();

            string verifiedEmail;
            var user = PasswordResetRules.FindEligibleGoogleVerifiedUser(candidateUsers, normalizedEmail, out verifiedEmail);
            if (user == null || string.IsNullOrWhiteSpace(verifiedEmail))
            {
                // Không gửi email cho địa chỉ chưa xác minh Google và trả về thông báo trung tính để tránh lộ danh sách tài khoản
                return model_Result<string>.Success(normalizedEmail, PasswordResetRules.GenericResetRequestedMessage);
            }

            DateTime utcNow = DateTime.UtcNow;

            var latestToken = await _db.PasswordResetTokens
                .Where(t => t.UserId == user.Id)
                .OrderByDescending(t => t.CreatedAtUtc)
                .FirstOrDefaultAsync();

            int waitSeconds;
            if (latestToken != null && PasswordResetRules.IsWithinResendCooldown(latestToken.CreatedAtUtc, utcNow, out waitSeconds))
            {
                // Không gửi lại trong thời gian chờ và trả về thông báo trung tính để không lộ trạng thái liên kết tài khoản
                return model_Result<string>.Success(verifiedEmail, PasswordResetRules.GenericResetRequestedMessage);
            }

            // Chỉ thu hồi các mã OTP cũ chưa xác minh; không hủy phiên đặt lại mật khẩu mà chủ tài khoản đã xác minh
            var activeUnverifiedTokens = await _db.PasswordResetTokens
                .Where(t => t.UserId == user.Id && !t.IsRevoked && t.UsedAtUtc == null && t.VerifiedAtUtc == null)
                .ToListAsync();
            foreach (var oldToken in activeUnverifiedTokens)
            {
                oldToken.IsRevoked = true;
            }

            string plainCode = PasswordResetRules.GenerateVerificationCode();
            var newToken = new PasswordResetToken
            {
                UserId = user.Id,
                VerifiedEmail = verifiedEmail,
                CodeHash = PasswordResetRules.ComputeSha256Hex(plainCode),
                FailedAttempts = 0,
                CreatedAtUtc = utcNow,
                ExpiresAtUtc = utcNow.AddMinutes(PasswordResetRules.CodeExpiryMinutes),
                IsRevoked = false
            };

            _db.PasswordResetTokens.Add(newToken);
            await _db.SaveChangesAsync();

            try
            {
                var emailModel = new PasswordResetEmailViewModel
                {
                    FullName = user.FullName,
                    Username = user.Username,
                    VerifiedEmail = verifiedEmail,
                    VerificationCode = plainCode,
                    ExpiryMinutes = PasswordResetRules.CodeExpiryMinutes,
                    RequestedAtDisplay = DateTime.Now.ToString("HH:mm dd/MM/yyyy")
                };

                string htmlBody = renderEmailHtml(emailModel);
                await _emailSender.SendHtmlEmailAsync(
                    verifiedEmail,
                    "[ITExam] Mã xác minh khôi phục mật khẩu",
                    htmlBody);
            }
            catch
            {
                // Nếu gửi email thất bại, xóa mã vừa tạo để người dùng không bị kẹt thời gian chờ gửi lại
                _db.PasswordResetTokens.Remove(newToken);
                await _db.SaveChangesAsync();
                return model_Result<string>.Fail("Không thể gửi email mã xác minh lúc này. Vui lòng thử lại sau hoặc liên hệ quản trị viên.");
            }

            return model_Result<string>.Success(
                verifiedEmail,
                PasswordResetRules.GenericResetRequestedMessage);
        }

        public async Task<model_Result<string>> VerifyResetCodeAsync(string email, string verificationCode)
        {
            string normalizedEmail = PasswordResetRules.NormalizeEmail(email);
            if (string.IsNullOrWhiteSpace(normalizedEmail))
            {
                return model_Result<string>.Fail("Vui lòng nhập lại địa chỉ email đã xác minh.");
            }

            var token = await _db.PasswordResetTokens
                .Include(t => t.User)
                .Include(t => t.User.UserLogins)
                .Where(t => t.VerifiedEmail.ToLower() == normalizedEmail &&
                            !t.IsRevoked &&
                            t.UsedAtUtc == null &&
                            t.VerifiedAtUtc == null)
                .OrderByDescending(t => t.CreatedAtUtc)
                .FirstOrDefaultAsync();

            if (token == null || token.User == null || !token.User.IsActive ||
                !token.User.UserLogins.Any(l => l.Provider == AuthProviderType.Google))
            {
                return model_Result<string>.Fail("Không tìm thấy mã xác minh hợp lệ cho email này. Vui lòng yêu cầu gửi lại mã.");
            }

            DateTime utcNow = DateTime.UtcNow;
            var eval = PasswordResetRules.EvaluateVerificationCode(token, verificationCode, utcNow);
            if (!eval.IsSuccess)
            {
                await _db.SaveChangesAsync();
                return model_Result<string>.Fail(eval.Message);
            }

            string sessionToken = PasswordResetRules.GenerateResetSessionToken();
            token.VerifiedAtUtc = utcNow;
            token.ResetSessionTokenHash = PasswordResetRules.ComputeSha256Hex(sessionToken);
            token.ResetSessionExpiresAtUtc = utcNow.AddMinutes(PasswordResetRules.ResetSessionExpiryMinutes);

            await _db.SaveChangesAsync();

            return model_Result<string>.Success(sessionToken, "Xác minh thành công. Vui lòng nhập mật khẩu mới.");
        }

        public async Task<model_Result<PasswordResetSessionInfo>> ValidateResetSessionAsync(string resetSessionToken)
        {
            if (string.IsNullOrWhiteSpace(resetSessionToken))
            {
                return model_Result<PasswordResetSessionInfo>.Fail("Phiên đặt lại mật khẩu không hợp lệ.");
            }

            string tokenHash = PasswordResetRules.ComputeSha256Hex(resetSessionToken);
            var token = await _db.PasswordResetTokens
                .Include(t => t.User)
                .Include(t => t.User.UserLogins)
                .FirstOrDefaultAsync(t => t.ResetSessionTokenHash == tokenHash);

            DateTime utcNow = DateTime.UtcNow;
            var eval = PasswordResetRules.EvaluateResetSession(token, resetSessionToken, utcNow);
            if (!eval.IsSuccess)
            {
                if (token != null && token.IsRevoked)
                {
                    await _db.SaveChangesAsync();
                }
                return model_Result<PasswordResetSessionInfo>.Fail(eval.Message);
            }

            if (token.User == null || !token.User.IsActive ||
                !token.User.UserLogins.Any(l => l.Provider == AuthProviderType.Google))
            {
                return model_Result<PasswordResetSessionInfo>.Fail("Tài khoản không đủ điều kiện đặt lại mật khẩu.");
            }

            return model_Result<PasswordResetSessionInfo>.Success(new PasswordResetSessionInfo
            {
                UserId = token.User.Id,
                Username = token.User.Username,
                VerifiedEmail = token.VerifiedEmail
            });
        }

        public async Task<model_Result<bool>> CompletePasswordResetAsync(
            string resetSessionToken,
            string newPassword,
            string confirmPassword)
        {
            if (string.IsNullOrWhiteSpace(resetSessionToken))
            {
                return model_Result<bool>.Fail("Phiên đặt lại mật khẩu không hợp lệ.");
            }

            string tokenHash = PasswordResetRules.ComputeSha256Hex(resetSessionToken);
            var token = await _db.PasswordResetTokens
                .Include(t => t.User)
                .Include(t => t.User.UserLogins)
                .FirstOrDefaultAsync(t => t.ResetSessionTokenHash == tokenHash);

            DateTime utcNow = DateTime.UtcNow;
            var eval = PasswordResetRules.EvaluateResetSession(token, resetSessionToken, utcNow);
            if (!eval.IsSuccess)
            {
                if (token != null && token.IsRevoked)
                {
                    await _db.SaveChangesAsync();
                }
                return model_Result<bool>.Fail(eval.Message);
            }

            string expectedSecurityStamp = token.User != null ? token.User.SecurityStamp : null;
            var apply = PasswordResetRules.ApplyPasswordReset(token.User, token, newPassword, confirmPassword, utcNow);
            if (!apply.IsSuccess)
            {
                return apply;
            }

            // Thực hiện ghi nguyên tử trong giao dịch: xác nhận token chưa bị thu hồi/dùng và SecurityStamp chưa thay đổi
            // để hai phiên đặt lại song song không thể cùng thành công và ghi đè mật khẩu của nhau.
            using (var transaction = _db.Database.BeginTransaction())
            {
                int claimedTokens = await _db.Database.ExecuteSqlCommandAsync(
                    @"UPDATE dbo.PasswordResetTokens
                      SET UsedAtUtc = @p0, IsRevoked = 1
                      WHERE Id = @p1
                        AND IsRevoked = 0
                        AND UsedAtUtc IS NULL
                        AND VerifiedAtUtc IS NOT NULL
                        AND ResetSessionExpiresAtUtc >= @p0",
                    utcNow,
                    token.Id);

                if (claimedTokens != 1)
                {
                    transaction.Rollback();
                    return model_Result<bool>.Fail("Phiên đặt lại mật khẩu đã được sử dụng hoặc không còn hiệu lực. Vui lòng thực hiện lại.");
                }

                int updatedUsers;
                if (expectedSecurityStamp == null)
                {
                    updatedUsers = await _db.Database.ExecuteSqlCommandAsync(
                        @"UPDATE dbo.Users
                          SET PasswordHash = @p0, SecurityStamp = @p1, UpdatedAt = @p2
                          WHERE Id = @p3 AND IsActive = 1 AND SecurityStamp IS NULL",
                        token.User.PasswordHash,
                        token.User.SecurityStamp,
                        token.User.UpdatedAt ?? DateTime.Now,
                        token.UserId);
                }
                else
                {
                    updatedUsers = await _db.Database.ExecuteSqlCommandAsync(
                        @"UPDATE dbo.Users
                          SET PasswordHash = @p0, SecurityStamp = @p1, UpdatedAt = @p2
                          WHERE Id = @p3 AND IsActive = 1 AND SecurityStamp = @p4",
                        token.User.PasswordHash,
                        token.User.SecurityStamp,
                        token.User.UpdatedAt ?? DateTime.Now,
                        token.UserId,
                        expectedSecurityStamp);
                }

                if (updatedUsers != 1)
                {
                    transaction.Rollback();
                    return model_Result<bool>.Fail("Tài khoản vừa được cập nhật mật khẩu ở phiên khác. Vui lòng thử đăng nhập hoặc yêu cầu mã mới.");
                }

                await _db.Database.ExecuteSqlCommandAsync(
                    @"UPDATE dbo.PasswordResetTokens
                      SET IsRevoked = 1
                      WHERE UserId = @p0 AND Id <> @p1 AND IsRevoked = 0",
                    token.UserId,
                    token.Id);

                transaction.Commit();
            }

            return model_Result<bool>.Success(true, "Đặt lại mật khẩu thành công. Bạn có thể đăng nhập bằng mật khẩu mới ngay bây giờ.");
        }
    }
}
