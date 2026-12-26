using System;
using System.Configuration;

namespace itexam_v2.Services
{
    /// <summary>Opt-in public QA smoke mode. Never confers access to application data.</summary>
    internal static class QaIsolation
    {
        internal const string Setting = "QA:IsolationMode";
        internal const string Host = "tuyensinhthcs.edu.vn";
        internal const string BlockedMessage = "External integrations and application operations are disabled in QA isolation mode.";
        // Test seam only; configuration changes on IIS require an application recycle.
        internal static Func<string> ReadSetting = () => ConfigurationManager.AppSettings[Setting];
        internal static bool Enabled => Parse(ReadSetting());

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

        internal static void ThrowIfEnabled()
        {
            if (Enabled) throw new InvalidOperationException(BlockedMessage);
        }
    }
}
