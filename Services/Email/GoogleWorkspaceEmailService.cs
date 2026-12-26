using System;
using System.Configuration;
using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Newtonsoft.Json;

namespace itexam_v2.Services.Email
{
    public interface IEmailSenderService
    {
        Task SendHtmlEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default(CancellationToken));
    }

    internal enum EmailDeliveryStage
    {
        Render,
        CredentialKeyLoad,
        TokenDelegation,
        GmailApi
    }

    internal sealed class EmailDeliveryException : Exception
    {
        internal EmailDeliveryException(EmailDeliveryStage stage, string reason, Exception innerException = null)
            : base(reason, innerException)
        {
            Stage = stage;
            SafeDiagnosticCode = DiagnosticCode(reason);
        }

        internal EmailDeliveryStage Stage { get; }
        internal string SafeDiagnosticCode { get; }

        // Never pass arbitrary exception text to a trace sink. Preserve operational
        // diagnosis with exact fixed codes and a strictly parsed numeric HTTP status.
        private static string DiagnosticCode(string reason)
        {
            switch (reason)
            {
                case "OTP email template rendering failed": return "render_failed";
                case "Configured service account key path is not allowed": return "key_path_not_allowed";
                case "Service account key file not found; check App_Data/keys_sa.json or the configured override": return "key_file_not_found";
                case "Service account key file is not readable by the application": return "key_file_unreadable";
                case "ITEXAM_GOOGLE_EMAIL_SA_JSON could not be loaded": return "inline_key_load_failed";
                case "Service account key file could not be loaded": return "key_file_load_failed";
                case "HostingEnvironment.MapPath could not map the configured service account key path":
                case "HostingEnvironment.MapPath returned no physical service account key path": return "key_map_failed";
                case "GoogleSenderEmail is missing from AppSettings.config": return "sender_missing";
                case "GoogleSenderEmail must be a mailbox address": return "sender_invalid";
                case "Google rejected the delegated token request: unauthorized_client": return "delegation_unauthorized_client";
                case "Google rejected the delegated token request: invalid_grant": return "delegation_invalid_grant";
                case "Google rejected the delegated token request: invalid_scope": return "delegation_invalid_scope";
                case "Google rejected the delegated token request": return "delegation_rejected";
                case "Could not acquire a delegated access token": return "delegation_token_failed";
                case "Delegated access token was empty": return "delegation_token_empty";
                case "Gmail API send failed":
                case "Email sender failed": return "gmail_send_failed";
            }

            const string prefix = "Gmail API rejected the message (HTTP ";
            if (reason != null && reason.Length == prefix.Length + 4 &&
                reason.StartsWith(prefix, StringComparison.Ordinal) && reason.EndsWith(")", StringComparison.Ordinal) &&
                int.TryParse(reason.Substring(prefix.Length, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int status) &&
                status >= 100 && status <= 599)
                return "gmail_http_" + status.ToString(CultureInfo.InvariantCulture);
            return "unknown";
        }
    }

    /// <summary>
    /// Gửi email HTML qua Gmail REST API bằng Google Service Account đã cấu hình trong hệ thống
    /// (Domain-Wide Delegation với tài khoản gửi GoogleSenderEmail).
    /// </summary>
    public class GoogleWorkspaceEmailService : IEmailSenderService
    {
        public const string GmailSendScope = "https://www.googleapis.com/auth/gmail.send";
        public const string ServiceAccountJsonEnvVar = "ITEXAM_GOOGLE_EMAIL_SA_JSON";
        public const string ServiceAccountKeyPathEnvVar = "ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH";
        public const string ServiceAccountKeyPathAppSetting = "GoogleEmail:ServiceAccountKeyPath";

        /// <summary>
        /// Vị trí mặc định cho khóa mới khi không cấu hình biến môi trường hay AppSetting: tệp chỉ đặt thủ công trên máy chủ,
        /// không commit (xem .gitignore) và không được đóng gói khi publish (xem itexam-v2.wpp.targets).
        /// </summary>
        public const string DeploymentKeyPath = "~/App_Data/keys_sa.json";
        private const string GmailSendEndpoint = "https://gmail.googleapis.com/gmail/v1/users/me/messages/send";

        private static readonly HttpClient _sharedHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static readonly Lazy<GoogleCredential> _gmailCredential = new Lazy<GoogleCredential>(LoadCredentialSync, LazyThreadSafetyMode.PublicationOnly);

        private readonly HttpClient _httpClient;
        private readonly Func<CancellationToken, Task<string>> _accessTokenProvider;
        private readonly string _senderEmail;
        private readonly string _senderDisplayName;

        public GoogleWorkspaceEmailService()
            : this(
                _sharedHttpClient,
                ct => ((ITokenAccess)_gmailCredential.Value).GetAccessTokenForRequestAsync(null, ct),
                ConfigurationManager.AppSettings["GoogleSenderEmail"],
                ConfigurationManager.AppSettings["GoogleSenderDisplayName"])
        {
        }

        internal GoogleWorkspaceEmailService(
            HttpClient httpClient,
            Func<CancellationToken, Task<string>> accessTokenProvider,
            string senderEmail,
            string senderDisplayName)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _accessTokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
            _senderEmail = (senderEmail ?? string.Empty).Trim();
            _senderDisplayName = string.IsNullOrWhiteSpace(senderDisplayName) ? "ITExam" : senderDisplayName.Trim();
        }

        /// <summary>
        /// Kiểm tra đường dẫn khóa Service Account phải nằm ngoài repo (không dùng lại tệp /App_Data/SA.json đã bị thu hồi).
        /// </summary>
        public static string ResolveKeyPath(string envKeyPath, string appSettingKeyPath)
        {
            bool configured = !string.IsNullOrWhiteSpace(envKeyPath) || !string.IsNullOrWhiteSpace(appSettingKeyPath);
            return configured ? ResolveExternalKeyPath(envKeyPath, appSettingKeyPath) : DeploymentKeyPath;
        }

        public static string ResolveExternalKeyPath(string envKeyPath, string appSettingKeyPath)
        {
            string configured = !string.IsNullOrWhiteSpace(envKeyPath)
                ? envKeyPath.Trim()
                : (appSettingKeyPath ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(configured))
            {
                throw new ConfigurationErrorsException(
                    "Chưa cấu hình khóa Google Service Account ngoài repo để gửi email. Hãy thiết lập biến môi trường '" +
                    ServiceAccountJsonEnvVar + "' hoặc '" + ServiceAccountKeyPathEnvVar +
                    "' (hoặc AppSetting '" + ServiceAccountKeyPathAppSetting + "' trỏ tới tệp bảo mật ngoài thư mục dự án).");
            }

            string normalized = configured.Replace('\\', '/');
            if (normalized.IndexOf("/App_Data/SA.json", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(normalized.TrimStart('~', '/'), "App_Data/SA.json", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConfigurationErrorsException(
                    "Không được sử dụng tệp '/App_Data/SA.json' trong repo cho việc gửi email. Vui lòng dùng khóa Service Account mới lưu ngoài mã nguồn.");
            }

            return configured;
        }

        private static GoogleCredential LoadCredentialSync()
        {
            QaIsolation.ThrowIfEnabled();
            string senderEmail = ConfigurationManager.AppSettings["GoogleSenderEmail"]?.Trim();
            string inlineJson = Environment.GetEnvironmentVariable(ServiceAccountJsonEnvVar);
            bool useInlineJson = !string.IsNullOrWhiteSpace(inlineJson);
            try
            {
                var serviceAccount = useInlineJson
                    ? CredentialFactory.FromJson<ServiceAccountCredential>(inlineJson)
                    : CredentialFactory.FromFile<ServiceAccountCredential>(ResolvePhysicalKeyPath(ResolveKeyPath(
                        Environment.GetEnvironmentVariable(ServiceAccountKeyPathEnvVar),
                        ConfigurationManager.AppSettings[ServiceAccountKeyPathAppSetting]), HostingEnvironment.MapPath));
                return serviceAccount
                    .ToGoogleCredential()
                    .CreateScoped(GmailSendScope)
                    .CreateWithUser(senderEmail);
            }
            catch (ConfigurationErrorsException ex)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "Configured service account key path is not allowed", ex);
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "Service account key file not found; check App_Data/keys_sa.json or the configured override", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "Service account key file is not readable by the application", ex);
            }
            catch (Exception ex) when (!(ex is EmailDeliveryException))
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad, useInlineJson
                    ? "ITEXAM_GOOGLE_EMAIL_SA_JSON could not be loaded"
                    : "Service account key file could not be loaded", ex);
            }
        }

        internal static string ResolvePhysicalKeyPath(string keyPath, Func<string, string> mapPath)
        {
            try
            {
                var physicalPath = Path.IsPathRooted(keyPath) ? keyPath : mapPath(keyPath);
                if (!string.IsNullOrWhiteSpace(physicalPath) && Path.IsPathRooted(physicalPath))
                    return physicalPath;
            }
            catch (Exception ex)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "HostingEnvironment.MapPath could not map the configured service account key path", ex);
            }
            throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                "HostingEnvironment.MapPath returned no physical service account key path");
        }

        public async Task SendHtmlEmailAsync(
            string toEmail,
            string subject,
            string htmlBody,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            QaIsolation.ThrowIfEnabled();
            if (string.IsNullOrWhiteSpace(_senderEmail))
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "GoogleSenderEmail is missing from AppSettings.config");
            try
            {
                if (!string.Equals(new MailAddress(_senderEmail).Address, _senderEmail, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException();
            }
            catch (FormatException ex)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.CredentialKeyLoad,
                    "GoogleSenderEmail must be a mailbox address", ex);
            }

            string accessToken;
            try
            {
                accessToken = await _accessTokenProvider(cancellationToken).ConfigureAwait(false);
            }
            catch (TokenResponseException ex)
            {
                string error = ex.Error?.Error;
                string reason = error == "unauthorized_client" || error == "invalid_grant" || error == "invalid_scope"
                    ? "Google rejected the delegated token request: " + error
                    : "Google rejected the delegated token request";
                throw new EmailDeliveryException(EmailDeliveryStage.TokenDelegation, reason, ex);
            }
            catch (Exception ex) when (!(ex is EmailDeliveryException) && !cancellationToken.IsCancellationRequested)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.TokenDelegation,
                    "Could not acquire a delegated access token", ex);
            }
            if (string.IsNullOrWhiteSpace(accessToken))
                throw new EmailDeliveryException(EmailDeliveryStage.TokenDelegation,
                    "Delegated access token was empty");

            try
            {
                string rawMessage = BuildRawMimeMessage(_senderEmail, _senderDisplayName, toEmail, subject, htmlBody);
                string payloadJson = JsonConvert.SerializeObject(new { raw = rawMessage });
                using (var request = new HttpRequestMessage(HttpMethod.Post, GmailSendEndpoint))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                    using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new EmailDeliveryException(EmailDeliveryStage.GmailApi,
                                $"Gmail API rejected the message (HTTP {(int)response.StatusCode})");
                    }
                }
            }
            catch (Exception ex) when (!(ex is EmailDeliveryException) && !cancellationToken.IsCancellationRequested)
            {
                throw new EmailDeliveryException(EmailDeliveryStage.GmailApi, "Gmail API send failed", ex);
            }
        }

        /// <summary>
        /// Tạo nội dung RFC 2822 MIME UTF-8 và mã hóa Base64Url theo chuẩn Gmail API.
        /// </summary>
        public static string BuildRawMimeMessage(
            string fromEmail,
            string fromDisplayName,
            string toEmail,
            string subject,
            string htmlBody)
        {
            string safeFrom = SanitizeEmailAddress(fromEmail, nameof(fromEmail));
            string safeTo = SanitizeEmailAddress(toEmail, nameof(toEmail));
            string safeDisplay = SanitizeHeaderText(fromDisplayName);
            string safeSubject = SanitizeHeaderText(subject);
            string body = htmlBody ?? string.Empty;

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(safeDisplay))
            {
                sb.Append("From: ").Append(EncodeRfc2047Utf8(safeDisplay)).Append(" <").Append(safeFrom).Append(">\r\n");
            }
            else
            {
                sb.Append("From: ").Append(safeFrom).Append("\r\n");
            }

            sb.Append("To: ").Append(safeTo).Append("\r\n");
            sb.Append("Subject: ").Append(EncodeRfc2047Utf8(safeSubject)).Append("\r\n");
            sb.Append("MIME-Version: 1.0\r\n");
            sb.Append("Content-Type: text/html; charset=UTF-8\r\n");
            sb.Append("Content-Transfer-Encoding: base64\r\n");
            sb.Append("\r\n");
            sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(body), Base64FormattingOptions.InsertLineBreaks));

            byte[] mimeBytes = Encoding.UTF8.GetBytes(sb.ToString());
            return ToBase64Url(mimeBytes);
        }

        private static string SanitizeEmailAddress(string email, string paramName)
        {
            string cleaned = SanitizeHeaderText(email);
            if (string.IsNullOrWhiteSpace(cleaned) || !cleaned.Contains("@"))
            {
                throw new ArgumentException("Địa chỉ email không hợp lệ.", paramName);
            }
            return cleaned;
        }

        private static string SanitizeHeaderText(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        }

        private static string EncodeRfc2047Utf8(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";
        }

        public static string ToBase64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');
        }
    }
}
