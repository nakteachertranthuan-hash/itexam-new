using System;
using System.Security.Cryptography;
using System.Text;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;

namespace itexam_v2.Helpers.Security
{
    /// <summary>
    /// Mã kích hoạt dùng một lần cho tài khoản nhập từ Excel: giáo viên phát riêng cho từng người,
    /// tài khoản chưa kích hoạt không đăng nhập được bằng mật khẩu hay Google.
    /// </summary>
    public static class AccountActivation
    {
        private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        private const int CodeLength = 10;
        private const int CodeHashIterations = 1000;

        public const string NotActivatedMessage =
            "Tài khoản chưa được kích hoạt. Vui lòng dùng mã kích hoạt do giáo viên phát tại trang Kích hoạt tài khoản.";

        public static bool RequiresActivation(AppUser user)
        {
            return user != null && !string.IsNullOrEmpty(user.ActivationCodeHash);
        }

        /// <summary>
        /// Chỉ thay mã chưa dùng của tài khoản HS/GV đang chờ kích hoạt; tài khoản đã kích hoạt không bị đụng tới.
        /// </summary>
        public static bool CanReissue(AppUser user)
        {
            return RequiresActivation(user) && user.IsActive &&
                (user.Role == UserRole.Student || user.Role == UserRole.Teacher);
        }

        public static string GenerateCode()
        {
            var bytes = new byte[CodeLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                var sb = new StringBuilder(CodeLength + 1);
                for (int i = 0; i < CodeLength; i++)
                {
                    if (i == CodeLength / 2) sb.Append('-');
                    sb.Append(Alphabet[NextIndex(rng, bytes)]);
                }
                return sb.ToString();
            }
        }

        public static string Normalize(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return string.Empty;
            var sb = new StringBuilder(code.Length);
            foreach (char c in code.ToUpperInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        public static string HashCode(string code)
        {
            return PasswordHasherHelper.HashSecret(Normalize(code), CodeHashIterations);
        }

        /// <summary>
        /// Xác minh mã và đặt mật khẩu riêng; mã bị xóa nên chỉ dùng được một lần.
        /// </summary>
        public static bool TryActivate(AppUser user, string code, string newPassword)
        {
            if (!RequiresActivation(user) || !user.IsActive || string.IsNullOrWhiteSpace(newPassword))
                return false;

            string normalized = Normalize(code);
            if (normalized.Length != CodeLength || !PasswordHasherHelper.VerifyPassword(normalized, user.ActivationCodeHash))
                return false;

            CompleteActivation(user, newPassword);
            return true;
        }

        internal static void CompleteActivation(AppUser user, string newPassword)
        {
            user.PasswordHash = PasswordHasherHelper.HashPassword(newPassword);
            user.ActivationCodeHash = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.Now;
        }

        private static int NextIndex(RandomNumberGenerator rng, byte[] buffer)
        {
            int limit = 256 - (256 % Alphabet.Length);
            while (true)
            {
                rng.GetBytes(buffer, 0, 1);
                if (buffer[0] < limit) return buffer[0] % Alphabet.Length;
            }
        }
    }
}
