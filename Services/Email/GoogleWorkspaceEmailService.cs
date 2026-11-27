using System;
using System.Configuration;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Google.Apis.Auth.OAuth2;
using Newtonsoft.Json;

namespace itexam_v2.Services.Email
{
    public interface IEmailSenderService
    {
        Task SendHtmlEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default(CancellationToken));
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

        private static readonly Lazy<GoogleCredential> _gmailCredential = new Lazy<GoogleCredential>(LoadCredentialSync);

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
            string senderEmail = ConfigurationManager.AppSettings["GoogleSenderEmail"]?.Trim();
            if (string.IsNullOrWhiteSpace(senderEmail))
            {
                throw new ConfigurationErrorsException("Chưa cấu hình 'GoogleSenderEmail' trong AppSettings.config.");
            }

            string inlineJson = Environment.GetEnvironmentVariable(ServiceAccountJsonEnvVar);
            if (!string.IsNullOrWhiteSpace(inlineJson))
            {
                var fromJson = CredentialFactory.FromJson<ServiceAccountCredential>(inlineJson);
                return fromJson
                    .ToGoogleCredential()
                    .CreateScoped(GmailSendScope)
                    .CreateWithUser(senderEmail);
            }

            string keyPath = ResolveKeyPath(
                Environment.GetEnvironmentVariable(ServiceAccountKeyPathEnvVar),
                ConfigurationManager.AppSettings[ServiceAccountKeyPathAppSetting]);

            string physicalPath = Path.IsPathRooted(keyPath)
                ? keyPath
                : (HostingEnvironment.MapPath(keyPath) ?? keyPath);

            if (!File.Exists(physicalPath))
            {
                throw new FileNotFoundException(
                    "Không tìm thấy tệp JSON của Google Service Account gửi email. Hãy đặt khóa mới tại '" + DeploymentKeyPath +
                    "' trên máy chủ hoặc cấu hình '" + ServiceAccountKeyPathEnvVar + "' / AppSetting '" + ServiceAccountKeyPathAppSetting + "'.",
                    physicalPath);
            }

            var serviceAccount = CredentialFactory.FromFile<ServiceAccountCredential>(physicalPath);
            return serviceAccount
                .ToGoogleCredential()
                .CreateScoped(GmailSendScope)
                .CreateWithUser(senderEmail);
        }

        public async Task SendHtmlEmailAsync(
            string toEmail,
            string subject,
            string htmlBody,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(_senderEmail))
            {
                throw new ConfigurationErrorsException("Chưa cấu hình 'GoogleSenderEmail' trong AppSettings.config.");
            }

            string rawMessage = BuildRawMimeMessage(_senderEmail, _senderDisplayName, toEmail, subject, htmlBody);
            string accessToken = await _accessTokenProvider(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException("Không lấy được access token từ Google Service Account để gửi email.");
            }

            string payloadJson = JsonConvert.SerializeObject(new { raw = rawMessage });
            using (var request = new HttpRequestMessage(HttpMethod.Post, GmailSendEndpoint))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        throw new InvalidOperationException(
                            string.Format("Gửi email qua Gmail API thất bại (HTTP {0}): {1}", (int)response.StatusCode, errorBody));
                    }
                }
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
