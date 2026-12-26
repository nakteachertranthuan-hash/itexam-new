using System;
using System.Configuration;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Web.Hosting;
using System.Web.Security;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using itexam_v2.Common.Enums;

namespace itexam_v2.Services
{
    /// <summary>Opt-in QA isolation. Smoke is anonymous and non-interactive; functional QA admits only the
    /// explicitly authorized synthetic local-auth exercise, never production or external integrations.</summary>
    internal static class QaIsolation
    {
        internal const string Setting = "QA:IsolationMode";
        internal const string Host = "tuyensinhthcs.edu.vn";
        internal const string BlockedMessage = "External integrations and application operations are disabled in QA isolation mode.";
        internal const string FunctionalModeSetting = "QA:FunctionalMode";
        internal const string FunctionalDigestSetting = "QA:FunctionalKeySha256";
        internal const string FunctionalIssuedSetting = "QA:FunctionalIssuedUtc";
        internal const string FunctionalExpiresSetting = "QA:FunctionalExpiresUtc";
        internal const string FunctionalUsernameSetting = "QA:FunctionalUsername";
        internal const string FunctionalUserIdSetting = "QA:FunctionalUserId";
        internal const string FunctionalPhysicalRootSetting = "QA:FunctionalPhysicalRoot";
        internal const string FunctionalHeader = "X-ITExam-QA-Key";
        internal const string FunctionalLoginPath = "/Account/Login";
        internal const string FunctionalProofPath = "/Account/QaSessionProof";
        internal const string FunctionalLogoutPath = "/Account/Logout";
        internal const int MaxFunctionalMinutes = 5;
        internal static readonly object FunctionalRequestKey = new object();

        // Test seams only; configuration changes on IIS require an application recycle.
        internal static Func<string> ReadSetting = () => ConfigurationManager.AppSettings[Setting];
        internal static Func<string, string> ReadFunctionalSetting = key => ConfigurationManager.AppSettings[key];
        internal static Func<DateTime> ReadUtcNow = () => DateTime.UtcNow;
        internal static Func<bool> ReadQaConnectionValid = ReadExactQaConnection;
        internal static Func<bool> ReadPhysicalRootValid = () => IsQaPhysicalRoot(HostingEnvironment.ApplicationPhysicalPath, File.GetAttributes) &&
            string.Equals(HostingEnvironment.ApplicationPhysicalPath?.TrimEnd('\\'), ReadFunctionalSetting(FunctionalPhysicalRootSetting), StringComparison.OrdinalIgnoreCase);
        private static readonly string[] FunctionalSettings =
        {
            FunctionalModeSetting, FunctionalDigestSetting, FunctionalIssuedSetting,
            FunctionalExpiresSetting, FunctionalUsernameSetting, FunctionalUserIdSetting, FunctionalPhysicalRootSetting
        };
        private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        // Any explicit functional-setting presence prevents accidentally opening ordinary production routes.
        internal static bool FunctionalRequested => FunctionalSettings.Any(key => ReadFunctionalSetting(key) != null);
        internal static bool Enabled => Parse(ReadSetting()) || FunctionalRequested;
        internal static bool FunctionalEnabled => TryReadFunctionalRun(out _);

        // Absent means production-compatible off. A malformed explicit setting fails closed.
        internal static bool Parse(string value)
        {
            if (value == null) return false;
            return !bool.TryParse(value, out bool enabled) || enabled;
        }

        internal static bool AllowsSmokeGet(string method, string host, string rawUrl, string path,
            string applicationPath, bool secure, bool hasCredentials)
        {
            if (!secure || hasCredentials || method != "GET" || applicationPath != "/" ||
                !string.Equals(host, Host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rawUrl, path, StringComparison.Ordinal))
                return false;
            return rawUrl == "/qa-smoke" || rawUrl == "/Account/Login" || rawUrl == "/Home/Privacy";
        }

        internal static bool AllowsFunctionalRequest(string method, string host, string rawHost,
            string rawUrl, string path, string applicationPath, bool secure, int port, bool hasForbiddenHeader, string[] keyHeaders)
        {
            if (!secure || port != 443 || hasForbiddenHeader || applicationPath != "/" ||
                !string.Equals(host, Host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rawHost, Host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rawUrl, path, StringComparison.Ordinal))
                return false;

            // No aliases, queries, encoded paths, static files, uploads, interactive exam routes or APIs.
            bool routeAllowed = (rawUrl == FunctionalLoginPath && (method == "GET" || method == "POST")) ||
                                (rawUrl == FunctionalProofPath && method == "GET") ||
                                (rawUrl == FunctionalLogoutPath && method == "POST");
            if (!routeAllowed || !TryReadFunctionalRun(out var run) || keyHeaders == null ||
                keyHeaders.Length != 1 || !TryDecodeCanonicalKey(keyHeaders[0], out var key))
                return false;

            using (var hasher = SHA256.Create())
            {
                var actual = hasher.ComputeHash(key);
                Array.Clear(key, 0, key.Length);
                int difference = 0;
                for (int i = 0; i < actual.Length; i++)
                    difference |= actual[i] ^ run.Digest[i];
                return difference == 0;
            }
        }

        internal static bool AllowsFunctionalPostForm(string path, string contentType, int contentLength,
            string[] formKeys, Func<string, int> valueCount)
        {
            if (contentLength <= 0 || contentLength > 8192 || contentType == null || formKeys == null ||
                !Regex.IsMatch(contentType, @"\Aapplication/x-www-form-urlencoded(?:;[ ]*charset=utf-8)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) || valueCount == null)
                return false;
            string[] expected = path == FunctionalLoginPath
                ? new[] { "__RequestVerificationToken", "UsernameOrEmail", "Password", "ReturnUrl" }
                : path == FunctionalLogoutPath
                    ? new[] { "__RequestVerificationToken" }
                    : Array.Empty<string>();
            return expected.Length != 0 && formKeys.Length == expected.Length &&
                expected.All(key => formKeys.Contains(key, StringComparer.Ordinal) && valueCount(key) == 1);
        }

        internal static bool IsConfiguredSyntheticUsername(string username)
        {
            return TryReadFunctionalRun(out var run) &&
                string.Equals(username, run.Username, StringComparison.Ordinal);
        }

        internal static bool IsConfiguredSyntheticStudent(int userId, string username, string email, UserRole role)
        {
            return role == UserRole.Student && TryReadFunctionalRun(out var run) && userId == run.UserId &&
                string.Equals(username, run.Username, StringComparison.Ordinal) &&
                string.Equals(email, username + "@example.invalid", StringComparison.Ordinal);
        }

        internal static bool HasExactFunctionalTicket(FormsIdentity identity, string username)
        {
            return identity != null && identity.IsAuthenticated && identity.Ticket != null &&
                !identity.Ticket.Expired && string.Equals(identity.Ticket.Name, username, StringComparison.Ordinal) &&
                IsConfiguredSyntheticUsername(username);
        }

        internal static bool TryGetFunctionalUserId(out int id)
        {
            id = 0;
            if (!TryReadFunctionalRun(out var run)) return false;
            id = run.UserId;
            return true;
        }

        internal static bool IsQaPhysicalRoot(string rawPath, Func<string, FileAttributes> getAttrs)
        {
            try
            {
                if (string.IsNullOrEmpty(rawPath) || !Regex.IsMatch(rawPath, @"\A[A-Za-z]:\\") || getAttrs == null)
                    return false;
                string path = rawPath.TrimEnd('\\');
                if (path.Contains("~") || path.Split('\\').Any(part => part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal))) return false;
                if (!string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return false;
                var directory = new DirectoryInfo(path);
                if (!string.Equals(directory.Name, "QA_itexam", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(directory.Parent?.Name, "httpdocs", StringComparison.OrdinalIgnoreCase)) return false;
                for (var current = directory; current != null; current = current.Parent)
                {
                    var attrs = getAttrs(current.FullName);
                    if ((attrs & FileAttributes.Directory) == 0 || (attrs & FileAttributes.ReparsePoint) != 0) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadFunctionalRun(out FunctionalRun run)
        {
            run = null;
            if (!string.Equals(ReadSetting(), "true", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ReadFunctionalSetting(FunctionalModeSetting), "true", StringComparison.OrdinalIgnoreCase))
                return false;
            string digest = ReadFunctionalSetting(FunctionalDigestSetting);
            string username = ReadFunctionalSetting(FunctionalUsernameSetting);
            string userId = ReadFunctionalSetting(FunctionalUserIdSetting);
            if (digest == null || !Regex.IsMatch(digest, @"\A[0-9a-f]{64}\z") ||
                username == null || !Regex.IsMatch(username, @"\Aqa_auth_[0-9a-f]{32}\z") ||
                !int.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0 ||
                id.ToString(CultureInfo.InvariantCulture) != userId ||
                !TryParseUtc(ReadFunctionalSetting(FunctionalIssuedSetting), out var issued) ||
                !TryParseUtc(ReadFunctionalSetting(FunctionalExpiresSetting), out var expires))
                return false;
            DateTime now = ReadUtcNow();
            if (issued > now || expires <= now || expires <= issued ||
                expires - issued > TimeSpan.FromMinutes(MaxFunctionalMinutes) || !ReadPhysicalRootValid() || !ReadQaConnectionValid())
                return false;

            var bytes = new byte[32];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(digest.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            run = new FunctionalRun(bytes, username, id);
            return true;
        }

        private static bool TryParseUtc(string value, out DateTime result)
        {
            return DateTime.TryParseExact(value, UtcFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);
        }

        private static bool TryDecodeCanonicalKey(string value, out byte[] key)
        {
            key = null;
            if (value == null || !Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{43}\z"))
                return false;
            try
            {
                var decoded = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
                string canonical = Convert.ToBase64String(decoded).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (decoded.Length != 32 || !string.Equals(canonical, value, StringComparison.Ordinal))
                    return false;
                key = decoded;
                return true;
            }
            catch (FormatException) { return false; }
        }

        private static bool ReadExactQaConnection()
        {
            try
            {
                var connection = ConfigurationManager.ConnectionStrings["ItExamDbConnection"];
                return connection != null && IsExactQaConnection(connection.ConnectionString, connection.ProviderName);
            }
            catch (ConfigurationErrorsException) { return false; }
        }

        internal static bool IsExactQaConnection(string connectionString, string providerName)
        {
            if (providerName != "System.Data.SqlClient" || string.IsNullOrWhiteSpace(connectionString))
                return false;
            try
            {
                var connection = new SqlConnectionStringBuilder(connectionString);
                return connection.DataSource == "103.28.36.192" && connection.InitialCatalog == "nhtuymh5_test_ai" &&
                    connection.UserID == "nhtuymh5_qa_javis" && !string.IsNullOrWhiteSpace(connection.Password) &&
                    !connection.IntegratedSecurity && !connection.PersistSecurityInfo &&
                    connection.MultipleActiveResultSets && connection.TrustServerCertificate &&
                    string.IsNullOrEmpty(connection.AttachDBFilename) && string.IsNullOrEmpty(connection.FailoverPartner);
            }
            catch (ArgumentException) { return false; }
        }

        internal static void ThrowIfEnabled()
        {
            if (Enabled) throw new InvalidOperationException(BlockedMessage);
        }

        private sealed class FunctionalRun
        {
            public readonly byte[] Digest;
            public readonly string Username;
            public readonly int UserId;
            public FunctionalRun(byte[] digest, string username, int userId) { Digest = digest; Username = username; UserId = userId; }
        }
    }
}
