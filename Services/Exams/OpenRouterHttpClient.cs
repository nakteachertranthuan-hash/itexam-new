using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Exams
{
    internal static class GradingClient
    {
        internal static IGeminiGradingClient Create() => Create(ConfigurationManager.AppSettings);

        internal static IGeminiGradingClient Create(NameValueCollection settings) =>
            string.IsNullOrWhiteSpace(settings["OpenRouter:ApiKey"])
                ? (IGeminiGradingClient)new GeminiHttpClient(settings)
                : new OpenRouterHttpClient(settings);

        internal static Task<AiConnectionResult[]> CheckConnectionsAsync(bool sheets)
        {
            var settings = ConfigurationManager.AppSettings;
            return Task.WhenAll(
                new GeminiHttpClient(settings).CheckConnectionAsync(settings["OpenRouter:ApiKey"]),
                new OpenRouterHttpClient(settings).CheckConnectionAsync(settings["Gemini:ApiKey"], sheets: sheets));
        }
    }

    internal sealed class OpenRouterHttpClient : IGeminiGradingClient
    {
        private const string DefaultModel = "google/gemini-3.5-flash";
        private const string DefaultBaseUrl = "https://openrouter.ai/api/v1";
        private const string ChatPath = "/chat/completions";
        private const string ResponsesPath = "/responses";
        private const int DefaultTimeoutSeconds = 120;
        private const int MaxTimeoutSeconds = 240;
        private const string ProbeImage = "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAKUlEQVR4nO3NMQEAAAjDMMC/52ECvlRA00nqs3m9AwAAAAAAAAAAgMMWx/EDPS4YA2MAAAAASUVORK5CYII=";
        private static readonly SemaphoreSlim QuotaGate = new SemaphoreSlim(1);
        private static DateTimeOffset _nextRequestUtc;
        private static DateTimeOffset _quotaUntilUtc;
        private static readonly HttpClient SharedHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };

        private readonly HttpClient _http;
        private readonly string _apiKey;
        private readonly Uri _endpoint;
        private readonly bool _shareQuota;
        private readonly bool _allowReasoning;

        internal OpenRouterHttpClient(NameValueCollection settings) : this(SharedHttp, settings, shareQuota: true) { }

        internal OpenRouterHttpClient(HttpClient http, NameValueCollection settings, bool shareQuota = false) :
            this(http, settings["OpenRouter:ApiKey"], settings["OpenRouter:Model"], settings["OpenRouter:ApiBaseUrl"], shareQuota,
                bool.TryParse(settings["OpenRouter:Reasoning"], out var allowReasoning) && allowReasoning,
                int.TryParse(settings["OpenRouter:TimeoutSeconds"], out var timeoutSeconds) ? timeoutSeconds : DefaultTimeoutSeconds) { }

        internal OpenRouterHttpClient(HttpClient http, string apiKey, string model, string baseUrl, bool shareQuota = false,
            bool allowReasoning = false, int timeoutSeconds = DefaultTimeoutSeconds)
        {
            _http = http;
            _apiKey = apiKey?.Trim();
            _shareQuota = shareQuota;
            _allowReasoning = allowReasoning;
            RequestTimeout = TimeSpan.FromSeconds(timeoutSeconds > 0 && timeoutSeconds <= MaxTimeoutSeconds
                ? timeoutSeconds : DefaultTimeoutSeconds);
            Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
            string baseAddress = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
            if (Regex.IsMatch(Model, @"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]{0,199}\z") &&
                Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
                string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo))
            {
                string path = uri.AbsolutePath.TrimEnd('/');
                if (path.EndsWith(ChatPath, StringComparison.OrdinalIgnoreCase))
                    path = path.Substring(0, path.Length - ChatPath.Length);
                else if (path.EndsWith(ResponsesPath, StringComparison.OrdinalIgnoreCase))
                    path = path.Substring(0, path.Length - ResponsesPath.Length);
                _endpoint = new Uri(uri.GetLeftPart(UriPartial.Authority) + path + ChatPath);
            }
        }

        public string Model { get; }
        internal TimeSpan RequestTimeout { get; }

        public bool Configured => _endpoint != null && !string.IsNullOrEmpty(_apiKey) &&
            Regex.IsMatch(_apiKey, @"\A[!-~]+\z") && !Model.Contains(_apiKey);

        internal async Task<AiConnectionResult> CheckConnectionAsync(string otherApiKey, bool sheets = true, TimeSpan? timeout = null)
        {
            var parts = new List<object> { new { type = "text", text = AiConnectionProbe.Prompt } };
            if (!sheets)
                parts.Add(ImagePart(ProbeImage));
            var result = await AiConnectionProbe.RunAsync("OpenRouter", Configured, Model,
                token => SendAsync(BuildPayload(parts, sheets, maxTokens: 1024), token), envelope =>
                {
                    var choice = envelope.SelectToken("choices[0]");
                    var content = choice?.SelectToken("message.content");
                    return (string)choice?["finish_reason"] == "stop" && content?.Type == JTokenType.String ? (string)content : null;
                }, _apiKey, otherApiKey, timeout).ConfigureAwait(false);
            if (!sheets)
            {
                if (result.Ok)
                    result.Hint = "Kết nối thành công với ảnh thử nghiệm.";
                else if (result.HttpStatus == 400 || result.HttpStatus == 404 || result.HttpStatus == 422)
                    result.Hint += " Chấm draw.io cần mô hình hỗ trợ ảnh và JSON theo schema.";
            }
            return result;
        }

        private static object ImagePart(string data) => new { type = "image_url", image_url = new { url = "data:image/png;base64," + data } };

        private HttpRequestMessage CreateRequest(string payload)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return request;
        }

        private JObject BuildPayload(List<object> parts, bool sheets, int maxTokens)
        {
            var body = JObject.FromObject(new
            {
                model = Model,
                messages = new[] { new { role = "user", content = parts } },
                max_tokens = maxTokens,
                provider = new { require_parameters = true },
                response_format = new
                {
                    type = "json_schema",
                    json_schema = new { name = "grading_results", strict = true, schema = GeminiHttpClient.BuildResponseSchema(sheets, strict: true) }
                }
            });
            if (!_allowReasoning)
                body["reasoning"] = new JObject { ["enabled"] = false };
            return body;
        }

        private async Task<HttpResponseMessage> SendAsync(JObject payload, CancellationToken token, bool throttle = false,
            string serialized = null)
        {
            while (true)
            {
                if (throttle)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (_nextRequestUtc > now)
                        await Task.Delay(_nextRequestUtc - now, token).ConfigureAwait(false);
                    _nextRequestUtc = DateTimeOffset.UtcNow.AddSeconds(2);
                }
                token.ThrowIfCancellationRequested();
                using (var request = CreateRequest(serialized ?? payload.ToString(Formatting.None)))
                {
                    var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                    try
                    {
                        if (payload["reasoning"] == null || !await ShouldRetryWithoutReasoningAsync(response).ConfigureAwait(false))
                            return response;
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                    response.Dispose();
                }
                payload.Remove("reasoning");
                serialized = null;
            }
        }

        private static async Task<bool> ShouldRetryWithoutReasoningAsync(HttpResponseMessage response)
        {
            bool notFound = response.StatusCode == HttpStatusCode.NotFound;
            if ((!notFound && response.StatusCode != HttpStatusCode.BadRequest) || response.Content == null)
                return false;
            var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            try
            {
                var envelope = JObject.Parse(error);
                error = (envelope["error"] ?? envelope["message"])?.ToString();
            }
            catch (JsonException) { }
            return error?.IndexOf("reasoning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (notFound && (error?.IndexOf("requested parameters", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    error?.IndexOf("no endpoints", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private async Task<HttpResponseMessage> SendGradingAsync(JObject payload, string serialized, CancellationToken token)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(RequestTimeout);
                return await SendAsync(payload, deadline.Token, _shareQuota, serialized).ConfigureAwait(false);
            }
        }

        public async Task<GeminiBatchResult> GradeAsync(IReadOnlyList<GeminiDrawing> drawings, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!Configured)
                return new GeminiBatchResult { Status = GeminiBatchStatus.Unavailable };
            if (GeminiHttpClient.ImagesExceedLimit(drawings))
                return new GeminiBatchResult { Status = GeminiBatchStatus.PayloadTooLarge };

            bool sheets = drawings.Any(drawing => drawing.Evidence != null);
            var parts = GeminiHttpClient.BuildParts(drawings, sheets, text => new { type = "text", text },
                ImagePart);
            var payload = BuildPayload(parts, sheets, maxTokens: 8192);
            var serialized = payload.ToString(Formatting.None);
            if (Encoding.UTF8.GetByteCount(serialized) >= GeminiHttpClient.MaxInlineBytes)
                return new GeminiBatchResult { Status = GeminiBatchStatus.PayloadTooLarge };

            if (_shareQuota)
                await QuotaGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_shareQuota)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (_quotaUntilUtc > now)
                        return new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited, RetryAfter = _quotaUntilUtc - now };
                }
                using (var response = await SendGradingAsync(payload, serialized, token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        return MapError((int)response.StatusCode, response.Headers.RetryAfter);

                    var envelope = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    var choice = envelope.SelectToken("choices[0]") as JObject;
                    if ((envelope["error"] ?? choice?["error"]) is JObject error)
                        return error["code"]?.Type == JTokenType.Integer
                            ? MapError((int)error["code"], response.Headers.RetryAfter) : Fail("provider_error");
                    var finishReason = (string)choice?["finish_reason"];
                    var content = choice?.SelectToken("message.content");
                    if (finishReason == "length")
                        return Fail(content?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)content)
                            ? "output_truncated_without_content" : "output_truncated", GeminiBatchStatus.OutputTruncated);
                    if (finishReason == "error" || finishReason == "content_filter")
                        return Fail("provider_error");
                    if (content?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)content))
                        return Fail("missing_content");
                    var rows = GeminiHttpClient.ReadResultRows((string)content, requireEnd: true);
                    if (rows == null)
                        return Fail("missing_results");
                    var results = GeminiHttpClient.ReadSuggestions(rows, sheets, _apiKey);
                    if (rows.Count != results.Count)
                        Trace.TraceWarning("OpenRouter grading: invalid suggestion fields or criterion totals.");
                    return new GeminiBatchResult { Status = GeminiBatchStatus.Success, Results = results };
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return Fail("request_timeout", GeminiBatchStatus.RequestTimedOut);
            }
            catch (HttpRequestException)
            {
                return Fail("transport", GeminiBatchStatus.Unavailable);
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException ||
                ex is ArgumentException || ex is FormatException || ex is OverflowException)
            {
                return Fail("malformed_response");
            }
            finally
            {
                if (_shareQuota)
                    QuotaGate.Release();
            }
        }

        private GeminiBatchResult MapError(int status, RetryConditionHeaderValue retry)
        {
            if (status == 429)
            {
                var retryAfter = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                if (_shareQuota)
                    _quotaUntilUtc = DateTimeOffset.UtcNow.Add(retryAfter > TimeSpan.FromSeconds(4)
                        ? retryAfter.Value : TimeSpan.FromSeconds(4));
                return new GeminiBatchResult { Status = GeminiBatchStatus.RateLimited, RetryAfter = retryAfter };
            }
            if (status == 413)
                return new GeminiBatchResult { Status = GeminiBatchStatus.PayloadTooLarge };
            if (status == 400 || status == 422)
                return Fail("invalid_request", GeminiBatchStatus.InvalidRequest);
            if (status == 401 || status == 402 || status == 403 || status == 404 || status == 503)
                return Fail("unavailable", GeminiBatchStatus.Unavailable);
            return Fail("http_error");
        }

        private static GeminiBatchResult Fail(string category, GeminiBatchStatus status = GeminiBatchStatus.Failed)
        {
            Trace.TraceWarning("OpenRouter grading: {0}", category);
            return new GeminiBatchResult { Status = status };
        }
    }
}
