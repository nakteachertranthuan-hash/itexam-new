using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using itexam_v2.Models.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Lessons
{
    internal static class VideoLessonContent
    {
        private static readonly Regex VideoId = new Regex(@"\A[A-Za-z0-9_-]{11}\z");
        private static readonly Regex Timestamp = new Regex(@"\A([0-9]{2,4}):([0-5][0-9])\z");
        internal const string StudyPolicy = "script-src 'self' 'unsafe-inline' https://www.youtube.com; "
            + "frame-src 'self' https://www.youtube-nocookie.com https://www.youtube.com; object-src 'none'; base-uri 'self'";
        internal const string PublishError = "Cần có video YouTube và ít nhất một câu hỏi hợp lệ trước khi xuất bản.";

        internal static bool TryGetVideoId(string text, out string videoId)
        {
            videoId = null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 2048 ||
                !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) ||
                (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
                !url.IsDefaultPort || url.UserInfo.Length != 0)
                return false;

            string path = url.AbsolutePath;
            string candidate = null;
            switch (url.IdnHost)
            {
                case "youtu.be":
                    candidate = path.TrimStart('/');
                    break;
                case "youtube.com":
                case "www.youtube.com":
                case "m.youtube.com":
                    if (path == "/watch")
                    {
                        var values = HttpUtility.ParseQueryString(url.Query).GetValues("v");
                        if (values?.Length == 1) candidate = values[0];
                    }
                    else if (path.StartsWith("/shorts/", StringComparison.Ordinal))
                        candidate = path.Substring("/shorts/".Length);
                    else if (path.StartsWith("/embed/", StringComparison.Ordinal))
                        candidate = path.Substring("/embed/".Length);
                    break;
                case "www.youtube-nocookie.com":
                case "youtube-nocookie.com":
                    if (path.StartsWith("/embed/", StringComparison.Ordinal))
                        candidate = path.Substring("/embed/".Length);
                    break;
            }
            if (candidate == null || !VideoId.IsMatch(candidate)) return false;
            videoId = candidate;
            return true;
        }

        internal static bool TryCreatePackage(string url, string json, out LessonInteractivePackage package, out string error)
        {
            package = null;
            error = "Hãy nhập URL video YouTube hợp lệ (watch, youtu.be, shorts hoặc embed).";
            if (!TryGetVideoId(url, out string videoId)) return false;

            error = "Hãy nhập từ 1 đến 50 câu hỏi, mỗi câu có mốc mm:ss riêng, ít nhất 2 lựa chọn và đúng một đáp án.";
            if (string.IsNullOrWhiteSpace(json) || json.Length > 128 * 1024) return false;

            var questions = new List<LessonInteractiveCheckpoint>();
            var times = new HashSet<int>();
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, MaxDepth = 5 })
                {
                    var entries = JArray.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (reader.Read() || entries.Count == 0 || entries.Count > 50) return false;
                    foreach (var entry in entries)
                    {
                        if (!(entry is JObject item) || item["time"]?.Type != JTokenType.String ||
                            item["prompt"]?.Type != JTokenType.String || !(item["options"] is JArray options) ||
                            options.Count < 2 || options.Count > 4 || options.Any(o => o.Type != JTokenType.String) ||
                            item["correct"]?.Type != JTokenType.Integer ||
                            !int.TryParse(item["correct"].ToString(Formatting.None), out int correct) ||
                            correct < 0 || correct >= options.Count)
                            return false;
                        var match = Timestamp.Match(((string)item["time"]).Trim());
                        if (!match.Success) return false;
                        int seconds = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 60 +
                            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                        string question = ((string)item["prompt"]).Trim();
                        var choices = options.Values<string>().Select(s => s.Trim()).ToArray();
                        if (!times.Add(seconds) || question.Length == 0 || question.Length > 500 ||
                            choices.Any(s => s.Length == 0 || s.Length > 200) ||
                            choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length) return false;
                        string optionsJson = JsonConvert.SerializeObject(choices);
                        if (optionsJson.Length > 2000) return false;
                        questions.Add(new LessonInteractiveCheckpoint
                        {
                            Key = "video-" + seconds.ToString(CultureInfo.InvariantCulture),
                            VideoTimeSeconds = seconds,
                            Prompt = question,
                            VideoOptionsJson = optionsJson,
                            AnswerJson = correct.ToString(CultureInfo.InvariantCulture)
                        });
                    }
                }
            }
            catch (JsonException) { return false; }

            var ordered = questions.OrderBy(q => q.VideoTimeSeconds).ToList();
            for (int i = 0; i < ordered.Count; i++) ordered[i].OrderIndex = i;
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
            {
                videoId,
                questions = ordered.Select(q => new { q.VideoTimeSeconds, q.Prompt, q.VideoOptionsJson, q.AnswerJson })
            }));
            using (var sha = SHA256.Create())
                package = new LessonInteractivePackage
                {
                    YouTubeVideoId = videoId, Html = "<p></p>", SizeBytes = bytes.Length, Checkpoints = ordered,
                    Sha256 = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant()
                };
            error = null;
            return true;
        }
    }
}
