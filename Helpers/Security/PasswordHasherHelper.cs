using System;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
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
        private static int _managedFallbackReported;

        public static string HashPassword(string password) => HashSecret(password, CurrentIterations);

        // Activation-code policy remains separate from password upgrades.
        internal static string HashSecret(string password, int iterations)
        {
            if (string.IsNullOrWhiteSpace(password))
                throw new ArgumentNullException(nameof(password), "Mật khẩu không được để trống.");
            if (iterations < 1 || iterations > MaximumIterations)
                throw new ArgumentOutOfRangeException(nameof(iterations));

            var salt = new byte[SaltSize];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            byte[] key = DeriveKey(password, salt, iterations);
            try
            {
                return iterations.ToString(CultureInfo.InvariantCulture) + "." +
                    Convert.ToBase64String(salt) + "." + Convert.ToBase64String(key);
            }
            finally { Array.Clear(key, 0, key.Length); }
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
            byte[] key = DeriveKey(password, salt, iterations);
            try { return FixedTimeEquals(key, expectedKey); }
            finally { Array.Clear(key, 0, key.Length); }
        }

        private static void ConsumeDummyWork(string password, int iterations)
        {
            byte[] key = DeriveKey(password, DummySalt, iterations);
            Array.Clear(key, 0, key.Length);
        }

        private static byte[] DeriveKey(string password, byte[] salt, int iterations)
        {
            // Same RFC 2898 algorithm, cost, UTF-8 password bytes and output
            // length. Prefer the OS provider on full-trust Windows. If unmanaged
            // calls are unavailable/denied, use the managed BCL at the same work
            // factor (slower, never silently weaken the password policy).
            if (TryDeriveWindowsKey(password, salt, iterations, out byte[] key)) return key;
            return DeriveManagedKey(password, salt, iterations);
        }

        internal static byte[] DeriveManagedKey(string password, byte[] salt, int iterations)
        {
            if (password == null || salt == null || salt.Length < 8 ||
                iterations < 1 || iterations > MaximumIterations)
                throw new ArgumentException("Invalid bounded PBKDF2 input.");
            if (Interlocked.Exchange(ref _managedFallbackReported, 1) == 0)
            {
                // Generic once-per-AppDomain health signal, no credentials,
                // user/peer ID, hash value, provider error or iteration input.
                try { Trace.TraceWarning("Password KDF native provider unavailable; using managed provider at the same work factor."); }
                catch { /* Telemetry failure must not prevent a legitimate password proof. */ }
            }
            using (var algorithm = new Rfc2898DeriveBytes(password, salt, iterations, HashAlgorithmName.SHA256))
                return algorithm.GetBytes(KeySize);
        }

        // Internal so Windows CI can assert native execution rather than
        // accidentally benchmarking the managed fallback. No secret logging.
        internal static bool TryDeriveWindowsKey(string password, byte[] salt, int iterations, out byte[] key)
        {
            key = null;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return false;
            try
            {
                return WindowsPbkdf2.TryDerive(password, salt, iterations, out key);
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (SecurityException) { return false; }
            catch (MethodAccessException) { return false; }
        }

        private static class WindowsPbkdf2
        {
            private const uint HmacProviderFlag = 0x00000008;
            private const int StatusNotSupported = unchecked((int)0xC00000BB);
            private const int StatusNotFound = unchecked((int)0xC0000225);

            internal static bool TryDerive(string password, byte[] salt, int iterations, out byte[] key)
            {
                key = null;
                if (password == null || salt == null || salt.Length < 8 ||
                    iterations < 1 || iterations > MaximumIterations)
                    throw new ArgumentException("Invalid bounded PBKDF2 input.");

                int status = BCryptOpenAlgorithmProvider(out SafeAlgorithmHandle handle, "SHA256",
                    "Microsoft Primitive Provider", HmacProviderFlag);
                using (handle)
                {
                    if (status == StatusNotSupported || status == StatusNotFound) return false;
                    if (status != 0 || handle == null || handle.IsInvalid)
                        throw new CryptographicException("Windows PBKDF2 provider unavailable.");

                    byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
                    byte[] output = new byte[KeySize];
                    try
                    {
                        status = BCryptDeriveKeyPBKDF2(handle, passwordBytes, (uint)passwordBytes.Length,
                            salt, (uint)salt.Length, (ulong)iterations, output, (uint)output.Length, 0);
                        if (status == StatusNotSupported) return false;
                        if (status != 0) throw new CryptographicException("Windows PBKDF2 derivation failed.");
                        key = output;
                        output = null; // ownership transferred to caller, which clears it
                        return true;
                    }
                    finally
                    {
                        Array.Clear(passwordBytes, 0, passwordBytes.Length);
                        if (output != null) Array.Clear(output, 0, output.Length);
                    }
                }
            }

            // Restrict DLL resolution to the Windows system directory. Do not
            // trust a DLL in the website or working directory.
            [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int BCryptOpenAlgorithmProvider(out SafeAlgorithmHandle phAlgorithm,
                string pszAlgId, string pszImplementation, uint dwFlags);

            [DllImport("bcrypt.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int BCryptDeriveKeyPBKDF2(SafeAlgorithmHandle hPrf,
                [In] byte[] pbPassword, uint cbPassword, [In] byte[] pbSalt, uint cbSalt,
                ulong cIterations, [Out] byte[] pbDerivedKey, uint cbDerivedKey, uint dwFlags);

            [DllImport("bcrypt.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);

            private sealed class SafeAlgorithmHandle : SafeHandleZeroOrMinusOneIsInvalid
            {
                public SafeAlgorithmHandle() : base(true) { }
                protected override bool ReleaseHandle() => BCryptCloseAlgorithmProvider(handle, 0) == 0;
            }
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
