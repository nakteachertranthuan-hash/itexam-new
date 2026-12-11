using System;
using System.Security.Cryptography;

namespace itexam_v2.Helpers.Security
{
    /// <summary>
    /// Helper mã hóa một chiều và xác thực mật khẩu người dùng bằng thuật toán PBKDF2 (Rfc2898DeriveBytes).
    /// </summary>
    public static class PasswordHasherHelper
    {
        private const int SaltSize = 16; // 128 bit
        private const int KeySize = 32;  // 256 bit
        private const int Iterations = 10000;

        /// <summary>
        /// Băm mật khẩu thuần thành chuỗi lưu trữ chứa số vòng lặp, Salt và Hash (ngăn cách bởi dấu chấm).
        /// </summary>
        public static string HashPassword(string password)
        {
            return HashSecret(password, Iterations);
        }

        internal static string HashSecret(string password, int iterations)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                throw new ArgumentNullException(nameof(password), "Mật khẩu không được để trống.");
            }

            using (var algorithm = new Rfc2898DeriveBytes(password, SaltSize, iterations, HashAlgorithmName.SHA256))
            {
                string key = Convert.ToBase64String(algorithm.GetBytes(KeySize));
                string salt = Convert.ToBase64String(algorithm.Salt);
                return $"{iterations}.{salt}.{key}";
            }
        }

        /// <summary>
        /// Kiểm tra mật khẩu người dùng nhập vào có khớp với chuỗi PasswordHash trong Database hay không.
        /// </summary>
        public static bool VerifyPassword(string password, string storedHash)
        {
            if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(storedHash))
            {
                return false;
            }

            string[] parts = storedHash.Split('.');
            if (parts.Length != 3 || !int.TryParse(parts[0], out int iterations))
            {
                return false;
            }

            try
            {
                byte[] salt = Convert.FromBase64String(parts[1]);
                byte[] expectedKey = Convert.FromBase64String(parts[2]);

                using (var algorithm = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
                {
                    byte[] actualKey = algorithm.GetBytes(KeySize);
                    return FixedTimeEquals(actualKey, expectedKey);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// So sánh hai mảng byte với thời gian hằng số nhằm chống tấn công đo thời gian (Timing Attack).
        /// </summary>
        private static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
            {
                return false;
            }

            int diff = 0;
            for (int i = 0; i < left.Length; i++)
            {
                diff |= left[i] ^ right[i];
            }
            return diff == 0;
        }
    }
}