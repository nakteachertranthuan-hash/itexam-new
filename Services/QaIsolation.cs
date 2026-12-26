using System;
using System.Configuration;
using System.Data.SqlClient;
using System.Data;
using System.Data.Common;
using System.Xml;
using System.Collections.Generic;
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
        internal const string FunctionalTargetFile = "App_Data/ITExamConfig/qa-functional-target.xml";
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
        internal static Func<FunctionalTarget> ReadTarget = ReadPrivateTarget;
        internal static Func<FunctionalTarget, bool> ReadQaConnectionValid = ReadExactQaConnection;
        internal static Func<FunctionalTarget, bool> ReadPhysicalRootValid = target => IsQaPhysicalRoot(HostingEnvironment.ApplicationPhysicalPath, File.GetAttributes) &&
            string.Equals(HostingEnvironment.ApplicationPhysicalPath?.TrimEnd('\\'), target?.PhysicalRoot, StringComparison.OrdinalIgnoreCase);
        private static readonly string[] FunctionalSettings =
        {
            FunctionalModeSetting, FunctionalDigestSetting, FunctionalIssuedSetting,
            FunctionalExpiresSetting, FunctionalUsernameSetting, FunctionalUserIdSetting
        };
        private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        // Any explicit functional-setting presence prevents accidentally opening ordinary production routes.
        internal static bool FunctionalRequested => FunctionalSettings.Any(key => ReadFunctionalSetting(key) != null) || PrivateTargetFileExists();

        private static bool PrivateTargetFileExists() => PrivateTargetFileExists(HostingEnvironment.ApplicationPhysicalPath, File.GetAttributes);

        internal static bool PrivateTargetFileExists(string root, Func<string, FileAttributes> getAttrs)
        {
            if (string.IsNullOrEmpty(root)) return false; // unhosted test/build process
            try
            {
                getAttrs(Path.Combine(root, FunctionalTargetFile.Replace('/', Path.DirectorySeparatorChar)));
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return true; } // ambiguous/inaccessible target is never ordinary production
        }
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

        // The IIS native original target is a server variable, never a request header.
        // Failure to obtain it is not permission to use a potentially normalized URL.
        internal static string ReadIisOriginalTarget(Func<string> readServerVariable)
        {
            try { return readServerVariable?.Invoke(); }
            catch (Exception) { return null; }
        }

        internal static bool AllowsFunctionalRequest(string method, string host, string rawHost,
            string rawUrl, string path, string iisOriginalTarget, string applicationPath, bool secure, int port, bool hasForbiddenHeader, string[] keyHeaders)
        {
            if (!secure || port != 443 || hasForbiddenHeader || applicationPath != "/" ||
                string.IsNullOrEmpty(iisOriginalTarget) ||
                !string.Equals(iisOriginalTarget, rawUrl, StringComparison.Ordinal) ||
                !string.Equals(rawUrl, path, StringComparison.Ordinal))
                return false;

            // No aliases, queries, encoded paths, static files, uploads, interactive exam routes or APIs.
            bool routeAllowed = (rawUrl == FunctionalLoginPath && (method == "GET" || method == "POST")) ||
                                (rawUrl == FunctionalProofPath && method == "GET") ||
                                (rawUrl == FunctionalLogoutPath && method == "POST");
            if (!routeAllowed || !TryReadFunctionalRun(out var run) ||
                !string.Equals(host, run.Target.Host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(rawHost, run.Target.Host, StringComparison.OrdinalIgnoreCase) || keyHeaders == null ||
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
                if (directory.Parent == null || directory.Parent.Parent == null) return false;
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
            var target = ReadTarget();
            if (!IsValidTarget(target)) return false;
            DateTime now = ReadUtcNow();
            if (issued > now || expires <= now || expires <= issued ||
                expires - issued > TimeSpan.FromMinutes(MaxFunctionalMinutes) || !ReadPhysicalRootValid(target) || !ReadQaConnectionValid(target))
                return false;

            var bytes = new byte[32];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(digest.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            run = new FunctionalRun(bytes, username, id, issued, expires, target);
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

        private static bool ReadExactQaConnection(FunctionalTarget target)
        {
            try
            {
                var connection = ConfigurationManager.ConnectionStrings["ItExamDbConnection"];
                return connection != null && IsExactQaConnection(connection.ConnectionString, connection.ProviderName, target);
            }
            catch (ConfigurationErrorsException) { return false; }
        }

        internal static bool IsExactQaConnection(string connectionString, string providerName, FunctionalTarget target)
        {
            if (!IsValidTarget(target) || providerName != "System.Data.SqlClient" || string.IsNullOrWhiteSpace(connectionString))
                return false;
            try
            {
                var connection = new SqlConnectionStringBuilder(connectionString);
                return connection.DataSource == target.DataSource && connection.InitialCatalog == target.Catalog &&
                    connection.UserID == target.Login && !string.IsNullOrWhiteSpace(connection.Password) &&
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

        internal sealed class FunctionalTarget
        {
            public string Host, PhysicalRoot, DataSource, Catalog, Login, DatabaseUser, OriginalLogin, ServerName, NonceSha256;
            public Guid RunId;
        }

        private static bool IsValidTarget(FunctionalTarget target)
        {
            if (target == null || target.RunId == Guid.Empty || target.Host == null ||
                Uri.CheckHostName(target.Host) != UriHostNameType.Dns ||
                target.Host != target.Host.ToLowerInvariant() || target.Host.EndsWith(".", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(target.PhysicalRoot) || target.PhysicalRoot.Contains("~") ||
                new[] { target.DataSource, target.Catalog, target.Login, target.DatabaseUser, target.OriginalLogin, target.ServerName }
                    .Any(v => string.IsNullOrWhiteSpace(v) || v.Trim() != v || v.Length > 128) ||
                new[] { "master", "model", "msdb", "tempdb", "distribution", "resource" }
                    .Contains(target.Catalog, StringComparer.OrdinalIgnoreCase) ||
                target.Login != target.OriginalLogin || target.NonceSha256 == null ||
                !Regex.IsMatch(target.NonceSha256, @"\A[0-9a-f]{64}\z")) return false;
            return true;
        }

        private static FunctionalTarget ReadPrivateTarget()
        {
            try
            {
                string file = Path.Combine(HostingEnvironment.ApplicationPhysicalPath, FunctionalTargetFile.Replace('/', Path.DirectorySeparatorChar));
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
                for (var parent = new FileInfo(file).Directory; parent != null; parent = parent.Parent)
                    if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                using (var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8192 }))
                {
                    var doc = new XmlDocument { XmlResolver = null };
                    doc.Load(reader);
                    var root = doc.DocumentElement;
                    string[] keys = { "environment", "host", "physicalRoot", "dataSource", "catalog", "login", "databaseUser", "originalLogin", "serverName", "runId", "nonceSha256" };
                    if (root == null || root.Name != "qaFunctionalTarget" || root.Attributes.Count != keys.Length ||
                        root.ChildNodes.Count != 0 || keys.Any(key => !root.HasAttribute(key)) ||
                        root.GetAttribute("environment") != "isolated-qa" ||
                        !Guid.TryParseExact(root.GetAttribute("runId"), "D", out var id)) return null;
                    var target = new FunctionalTarget
                    {
                        Host = root.GetAttribute("host"), PhysicalRoot = root.GetAttribute("physicalRoot"),
                        DataSource = root.GetAttribute("dataSource"), Catalog = root.GetAttribute("catalog"),
                        Login = root.GetAttribute("login"), DatabaseUser = root.GetAttribute("databaseUser"),
                        OriginalLogin = root.GetAttribute("originalLogin"), ServerName = root.GetAttribute("serverName"),
                        RunId = id, NonceSha256 = root.GetAttribute("nonceSha256")
                    };
                    return IsValidTarget(target) ? target : null;
                }
            }
            catch (Exception) { return null; }
        }

        // The marker is independently provisioned only in the approved disposable QA database.
        // No marker table is ever created by application code or by production migrations.
        internal static bool VerifyConfiguredDatabaseMarker()
        {
            if (!TryReadFunctionalRun(out _)) return false;
            try
            {
                using (var connection = new SqlConnection(ConfigurationManager.ConnectionStrings["ItExamDbConnection"].ConnectionString))
                    return VerifyDatabaseMarker(connection, null);
            }
            catch (Exception) { return false; }
        }

        internal static bool VerifyDatabaseMarker(DbConnection connection, DbTransaction transaction)
        {
            if (!TryReadFunctionalRun(out var run) || connection == null) return false;
            bool openedHere = false;
            try
            {
                if (connection.State != ConnectionState.Open)
                {
                    if (transaction != null) return false;
                    connection.Open();
                    openedHere = true;
                }
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandTimeout = 5;
                    command.CommandText = @"SELECT DB_NAME(), USER_NAME(), ORIGINAL_LOGIN(), SUSER_SNAME(),
                        CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')), SYSUTCDATETIME(),
                        RunNonceSha256, FixtureUserId, FixtureUsername, ExpiresUtc, EnvironmentName, TargetHost, TargetPhysicalRoot
                        FROM dbo.QaFunctionalRunMarker WITH (HOLDLOCK) WHERE RunId = @run";
                    var parameter = command.CreateParameter();
                    parameter.ParameterName = "@run"; parameter.DbType = DbType.Guid; parameter.Value = run.Target.RunId;
                    command.Parameters.Add(parameter);
                    using (var result = command.ExecuteReader(CommandBehavior.SingleResult))
                    {
                        if (!result.Read() || Enumerable.Range(0, 13).Any(i => result.IsDBNull(i))) return false;
                        bool valid = result.GetString(0) == run.Target.Catalog && result.GetString(1) == run.Target.DatabaseUser &&
                            result.GetString(2) == run.Target.OriginalLogin && result.GetString(3) == run.Target.Login &&
                            result.GetString(4) == run.Target.ServerName && result.GetDateTime(5) >= run.Issued && result.GetDateTime(5) < run.Expires &&
                            result.GetString(6) == run.Target.NonceSha256 && result.GetInt32(7) == run.UserId &&
                            result.GetString(8) == run.Username && result.GetDateTime(9) == run.Expires &&
                            result.GetString(10) == "isolated-qa" && result.GetString(11) == run.Target.Host &&
                            result.GetString(12) == run.Target.PhysicalRoot && ReadUtcNow() < run.Expires;
                        return valid && !result.Read();
                    }
                }
            }
            catch (Exception) { return false; }
            finally { if (openedHere) connection.Close(); }
        }

        private sealed class FunctionalRun
        {
            public readonly byte[] Digest;
            public readonly string Username;
            public readonly int UserId;
            public readonly DateTime Issued, Expires;
            public readonly FunctionalTarget Target;
            public FunctionalRun(byte[] digest, string username, int userId, DateTime issued, DateTime expires, FunctionalTarget target) { Digest = digest; Username = username; UserId = userId; Issued = issued; Expires = expires; Target = target; }
        }
    }
}
