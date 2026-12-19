using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Exams
{
    internal sealed class AiConnectionResult
    {
        public string Provider { get; set; }
        public bool Configured { get; set; }
        public string Model { get; set; }
        public bool Ok { get; set; }
        public int? HttpStatus { get; set; }
        public long ElapsedMs { get; set; }
        public string Hint { get; set; }
        public string Error { get; set; }
    }

    internal static class AiConnectionProbe
    {
        internal const string Prompt = "Return only this JSON object: {\"results\":[]}.";

        internal static async Task<AiConnectionResult> RunAsync(string provider, bool configured, string model,
            Func<HttpRequestMessage> createRequest, HttpClient http, Func<JObject, string> extractContent,
            string apiKey, string otherApiKey, TimeSpan? timeout = null)
        {
            var result = new AiConnectionResult
            {
                Provider = provider, Configured = configured, Model = SafeText(model, apiKey, otherApiKey)
            };
            if (!configured)
            {
                result.Hint = string.IsNullOrWhiteSpace(apiKey) ? "Chưa cấu hình " + provider + ":ApiKey."
                    : "Cấu hình không hợp lệ. Kiểm tra API key, tên mô hình và địa chỉ API.";
                return result;
            }

            var elapsed = Stopwatch.StartNew();
            using (var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15)))
            try
            {
                using (var request = createRequest())
                using (var response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false))
                {
                    int status = (int)response.StatusCode;
                    result.HttpStatus = status;
                    string body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    JObject envelope = null;
                    try { envelope = JObject.Parse(body); }
                    catch (JsonException) { }
                    var choice = (envelope?["choices"] as JArray)?.FirstOrDefault() as JObject;
                    var error = envelope?["error"] as JObject ?? choice?["error"] as JObject;
                    var message = error?["message"];
                    result.Error = SafeText(message?.Type == JTokenType.String ? (string)message : null, apiKey, otherApiKey);
                    if (!response.IsSuccessStatusCode || error != null)
                    {
                        int? providerCode = (error?["code"] as JValue)?.Value is long code && code >= 400 && code <= 599
                            ? (int?)code : null;
                        result.Hint = StatusHint(response.IsSuccessStatusCode ? providerCode ?? status : status);
                        return result;
                    }
                    var content = envelope == null ? null : extractContent(envelope);
                    result.Ok = !string.IsNullOrWhiteSpace(content) &&
                        GeminiHttpClient.ReadResultRows(content, requireEnd: true)?.Count == 0;
                    result.Hint = result.Ok ? "Kết nối thành công." : "Mô hình không trả về JSON thử nghiệm hợp lệ.";
                }
            }
            catch (OperationCanceledException)
            {
                result.Hint = "Hết thời gian chờ phản hồi từ nhà cung cấp.";
            }
            catch (HttpRequestException)
            {
                result.Hint = "Không kết nối được nhà cung cấp. Kiểm tra mạng, DNS hoặc TLS trên máy chủ.";
            }
            catch (JsonException)
            {
                result.Hint = "Mô hình không trả về JSON thử nghiệm hợp lệ.";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)
            {
                result.Hint = "Không đọc được phản hồi. Kiểm tra cấu hình địa chỉ API và mô hình.";
            }
            finally
            {
                result.ElapsedMs = elapsed.ElapsedMilliseconds;
            }
            return result;
        }

        private static string StatusHint(int status)
        {
            switch (status)
            {
                case 400: return "Yêu cầu bị từ chối. Kiểm tra API key và mô hình đã cấu hình.";
                case 401:
                case 403: return "API key không hợp lệ, bị khóa hoặc không có quyền dùng mô hình.";
                case 402: return "Tài khoản hoặc API key không đủ số dư.";
                case 404: return "Không tìm thấy mô hình hoặc địa chỉ API.";
                case 429: return "Đã hết hạn mức hoặc gửi quá nhiều yêu cầu.";
                default: return status >= 500 ? "Nhà cung cấp đang gặp sự cố. Vui lòng thử lại sau." : "Nhà cung cấp báo lỗi.";
            }
        }

        private static string SafeText(string text, params string[] keys)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            text = new string(WebUtility.HtmlDecode(text).Where(ch => !char.IsControl(ch)).ToArray());
            var secrets = keys.Where(key => !string.IsNullOrWhiteSpace(key)).Select(key => key.Trim())
                .SelectMany(key => new[] { key, WebUtility.UrlEncode(key), Uri.EscapeDataString(key) })
                .Distinct().OrderByDescending(key => key.Length).Select(Regex.Escape).ToArray();
            if (secrets.Length > 0)
                text = Regex.Replace(text, string.Join("|", secrets), "[đã ẩn]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return ExamPracticeRules.Truncate(text, 400);
        }
    }
}
