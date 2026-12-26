using System;
using System.Globalization;
using System.Security.Cryptography;

namespace itexam_v2.Helpers.Security
{
    /// <summary>PBKDF2-HMAC-SHA256. The stored cost is the password policy version.</summary>
    public static class PasswordHasherHelper
    {
        private const int SaltSize = 16;
        private const int KeySize = 32;
        // V1 = 10,000 iterations; V2 = 600,000. Retain the existing three-field
        // envelope so the previous binary can verify V2 during rollback.
        internal const int CurrentIterations = 600000;
        private const int MaximumIterations = 1200000;
        private const int MaximumStoredHashLength = 500;
        private static readonly byte[] DummySalt = new byte[SaltSize];

        public static string HashPassword(string password) => HashSecret(password, CurrentIterations);

        // Activation-code policy remains separate from password upgrades.
        internal static string HashSecret(string password, int iterations)
        {
            if (string.IsNullOrWhiteSpace(password))
                throw new ArgumentNullException(nameof(password), "Mật khẩu không được để trống.");
            if (iterations < 1 || iterations > MaximumIterations)
                throw new ArgumentOutOfRangeException(nameof(iterations));

            using (var algorithm = new Rfc2898DeriveBytes(password, SaltSize, iterations, HashAlgorithmName.SHA256))
            {
                string key = Convert.ToBase64String(algorithm.GetBytes(KeySize));
                string salt = Convert.ToBase64String(algorithm.Salt);
                return iterations.ToString(CultureInfo.InvariantCulture) + "." + salt + "." + key;
            }
        }

        public static bool VerifyPassword(string password, string storedHash)
        {
            if (string.IsNullOrWhiteSpace(password) ||
                !TryParse(storedHash, out int iterations, out byte[] salt, out byte[] expectedKey))
                return false;
            return VerifyParsed(password, iterations, salt, expectedKey);
        }

        /// <summary>
        /// Verify a local-login credential before the SQL row lock. Unknown or malformed
        /// credentials still consume the current-policy KDF budget; a failed legacy
        /// proof consumes the remaining budget to avoid an inexpensive account oracle.
        /// A replacement is only a proposal; the caller must recheck exact stored hash
        /// and persist it atomically with an allowed login.
        /// </summary>
        internal static bool VerifyForSignIn(string password, string storedHash, out string upgradedHash)
        {
            upgradedHash = null;
            if (string.IsNullOrWhiteSpace(password))
                return false;
            if (!TryParse(storedHash, out int iterations, out byte[] salt, out byte[] expectedKey))
            {
                ConsumeDummyWork(password, CurrentIterations);
                return false;
            }

            bool valid = VerifyParsed(password, iterations, salt, expectedKey);
            if (iterations < CurrentIterations)
            {
                if (valid)
                    upgradedHash = HashPassword(password);
                else
                    ConsumeDummyWork(password, CurrentIterations - iterations);
            }
            return valid;
        }

        private static bool TryParse(string storedHash, out int iterations, out byte[] salt, out byte[] expectedKey)
        {
            iterations = 0;
            salt = expectedKey = null;
            if (string.IsNullOrWhiteSpace(storedHash) || storedHash.Length > MaximumStoredHashLength)
                return false;

            string[] parts = storedHash.Split('.');
            if (parts.Length != 3 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) ||
                iterations < 1 || iterations > MaximumIterations)
                return false;

            try
            {
                salt = Convert.FromBase64String(parts[1]);
                expectedKey = Convert.FromBase64String(parts[2]);
                // The previous writer always uses 16 bytes; keep valid historical
                // hashes with the minimum 8-byte salt previously accepted by .NET.
                return salt.Length >= 8 && expectedKey.Length == KeySize;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static bool VerifyParsed(string password, int iterations, byte[] salt, byte[] expectedKey)
        {
            using (var algorithm = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
                return FixedTimeEquals(algorithm.GetBytes(KeySize), expectedKey);
        }

        private static void ConsumeDummyWork(string password, int iterations)
        {
            using (var algorithm = new Rfc2898DeriveBytes(password, DummySalt, iterations, HashAlgorithmName.SHA256))
                algorithm.GetBytes(KeySize);
        }

        private static bool FixedTimeEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++) diff |= left[i] ^ right[i];
            return diff == 0;
        }
    }
}
