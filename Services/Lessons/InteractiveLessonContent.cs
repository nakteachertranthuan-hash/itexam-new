using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using itexam_v2.Models.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Lessons
{
    internal static class InteractiveLessonContent
    {
        internal const int MaxBytes = 3 * 1024 * 1024;
        internal const string ManifestId = "itexam-checkpoints";
        internal const string PublishError = "Cần có tệp HTML tương tác với ít nhất một checkpoint hợp lệ trước khi xuất bản.";
        internal const string CheckpointKeyChangeError = "Muốn thay đổi mã checkpoint, hãy tải lại tệp HTML với danh sách mã mới.";
        internal const string FramePolicy = "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; "
            + "style-src 'unsafe-inline'; img-src data: blob:; font-src data:; media-src data: blob:; "
            + "connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors 'self'";

        private const int MaxCheckpoints = 50;
        private const int MaxCheckpointJsonLength = 256 * 1024;
        private const string ManifestError = "Tệp HTML phải có đúng một khối script application/json có id itexam-checkpoints.";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex KeyPattern = new Regex(@"\A[A-Za-z0-9_-]{1,64}\z");
        private static readonly Regex ScriptEnd = new Regex(@"</script[\t\n\f\r ]*>\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool CanPublish(LessonContentType type, bool hasCheckpoints)
        {
            return type == LessonContentType.RichText || (type == LessonContentType.InteractiveHtml && hasCheckpoints);
        }

        internal static string AddFrameBridge(string html, string script)
        {
            int position = SkipPreamble(html, 0);
            position = SkipPreamble(html, SkipTag(html, position, "<!doctype"));
            position = SkipPreamble(html, SkipTag(html, position, "<html"));
            position = SkipTag(html, position, "<head");
            return html.Insert(position, "<script>\n" + script + "\n//# sourceURL=itexam-lesson.js?v=3\n</script>");
        }

        private static int SkipPreamble(string html, int position)
        {
            while (position < html.Length)
            {
                if (IsHtmlSpace(html[position]))
                    position++;
                else if (MatchesAt(html, position, "<!--"))
                {
                    int end = html.IndexOf("-->", position + 4, StringComparison.Ordinal);
                    if (end < 0)
                        break;
                    position = end + 3;
                }
                else
                    break;
            }
            return position;
        }

        private static int SkipTag(string html, int position, string start)
        {
            int next = position + start.Length;
            if (next >= html.Length || !MatchesAt(html, position, start) ||
                (!IsHtmlSpace(html[next]) && html[next] != '>'))
                return position;

            char quote = '\0';
            for (int i = next; i < html.Length; i++)
            {
                char ch = html[i];
                if (quote != '\0')
                {
                    if (ch == quote) quote = '\0';
                }
                else if (ch == '"' || ch == '\'') quote = ch;
                else if (ch == '>') return i + 1;
                else if (ch == '<') break;
            }
            return position;
        }

        private static bool MatchesAt(string html, int position, string text)
        {
            return html.Length - position >= text.Length &&
                string.Compare(html, position, text, 0, text.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static bool IsHtmlSpace(char ch) => ch == ' ' || ch == '\t' || ch == '\n' || ch == '\f' || ch == '\r';

        internal static bool TryReadUpload(Stream input, string fileName, int contentLength,
            out LessonInteractivePackage package, out string error)
        {
            package = null;
            error = "Chỉ hỗ trợ tệp .html mã hóa UTF-8.";
            if (input == null || fileName == null || !fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                return false;

            error = "Tệp HTML phải có dung lượng từ 1 byte đến 3 MB.";
            if (contentLength <= 0 || contentLength > MaxBytes)
                return false;

            using (var buffer = new MemoryStream(contentLength))
            {
                var bytes = new byte[8192];
                int read;
                while ((read = input.Read(bytes, 0, bytes.Length)) > 0)
                {
                    if (buffer.Length + read > MaxBytes)
                        return false;
                    buffer.Write(bytes, 0, read);
                }

                if (buffer.Length == 0)
                    return false;

                try
                {
                    var data = buffer.GetBuffer();
                    int start = buffer.Length >= 3 && data[0] == 0xef && data[1] == 0xbb && data[2] == 0xbf ? 3 : 0;
                    return TryParseHtml(Utf8.GetString(data, start, (int)buffer.Length - start), out package, out error);
                }
                catch (DecoderFallbackException)
                {
                    error = "Tệp HTML không dùng mã hóa UTF-8 hợp lệ.";
                    return false;
                }
            }
        }

        internal static bool TryParseHtml(string html, out LessonInteractivePackage package, out string error)
        {
            package = null;
            error = "Tệp HTML phải có dung lượng từ 1 byte đến 3 MB.";
            if (string.IsNullOrWhiteSpace(html) || Utf8.GetByteCount(html) > MaxBytes)
                return false;

            var document = new HtmlDocument { OptionMaxNestedChildNodes = 256 };
            try
            {
                document.LoadHtml(html);
            }
            catch (InvalidProgramException)
            {
                error = "Cấu trúc tệp HTML quá phức tạp.";
                return false;
            }

            var matches = document.DocumentNode.Descendants()
                .Where(n => n.Attributes.Any(a => a.Name == "id" && HtmlEntity.DeEntitize(a.Value) == ManifestId)).Take(2).ToList();
            error = ManifestError;
            if (matches.Count != 1)
                return false;

            var manifest = matches[0];
            if (manifest.Name != "script" || manifest.Attributes.Count(a => a.Name == "id") != 1 ||
                manifest.Attributes.Count(a => a.Name == "type") != 1 ||
                !string.Equals(manifest.GetAttributeValue("type", string.Empty).Trim(),
                    "application/json", StringComparison.OrdinalIgnoreCase))
                return false;

            string source = manifest.OuterHtml;
            int offset = manifest.StreamPosition;
            if (offset < 0 || offset + source.Length > html.Length || !ScriptEnd.IsMatch(source) ||
                string.CompareOrdinal(html, offset, source, 0, source.Length) != 0)
                return false;

            if (!TryParseCheckpoints(manifest.InnerHtml, out var checkpoints, out error))
                return false;

            string stripped = html.Remove(offset, source.Length);
            if (string.IsNullOrWhiteSpace(stripped))
            {
                error = "Tệp HTML chưa có nội dung bài học.";
                return false;
            }

            var payload = Utf8.GetBytes(stripped);
            using (var sha = SHA256.Create())
            {
                package = new LessonInteractivePackage
                {
                    Html = stripped,
                    Sha256 = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", string.Empty).ToLowerInvariant(),
                    SizeBytes = payload.Length,
                    Checkpoints = checkpoints
                };
            }
            return true;
        }

        internal static bool TryParseCheckpoints(string json, out ICollection<LessonInteractiveCheckpoint> checkpoints, out string error)
        {
            checkpoints = null;
            error = "Danh sách checkpoint phải là mảng JSON gồm từ 1 đến 50 mục, mỗi mục có id, prompt và answer hợp lệ.";
            if (string.IsNullOrWhiteSpace(json) || json.Length > MaxCheckpointJsonLength)
                return false;

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parsed = new List<LessonInteractiveCheckpoint>();
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json))
                { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal, MaxDepth = 8 })
                {
                    var items = JArray.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (reader.Read() || items.Count == 0 || items.Count > MaxCheckpoints)
                        return false;

                    foreach (var item in items)
                    {
                        if (!(item is JObject entry) || entry["id"]?.Type != JTokenType.String ||
                            entry["prompt"]?.Type != JTokenType.String)
                            return false;

                        string key = (string)entry["id"];
                        string prompt = ((string)entry["prompt"]).Trim();
                        var answer = entry["answer"];
                        var ignoreOrder = entry["ignoreOrder"];
                        if (!KeyPattern.IsMatch(key) || !keys.Add(key) || prompt.Length == 0 || prompt.Length > 500 ||
                            (ignoreOrder != null && (!(answer is JArray) || ignoreOrder.Type != JTokenType.Boolean)) ||
                            !(IsAnswerValue(answer) || (answer is JArray choices && choices.Count > 0 && choices.All(IsAnswerValue))))
                            return false;

                        string answerJson = answer.ToString(Formatting.None);
                        if (answerJson.Length > 2000)
                            return false;

                        parsed.Add(new LessonInteractiveCheckpoint
                        {
                            Key = key,
                            Prompt = prompt,
                            AnswerJson = answerJson,
                            IgnoreAnswerOrder = (bool?)ignoreOrder ?? false,
                            OrderIndex = parsed.Count
                        });
                    }
                }
            }
            catch (JsonException)
            {
                return false;
            }

            checkpoints = parsed;
            error = null;
            return true;
        }

        internal static bool IsValidCheckpointKey(string value) => value != null && KeyPattern.IsMatch(value);

        internal static bool HasSameCheckpointKeys(IEnumerable<string> current, IEnumerable<LessonInteractiveCheckpoint> edited) =>
            new HashSet<string>(current, StringComparer.Ordinal).SetEquals(edited.Select(checkpoint => checkpoint.Key));

        private static bool IsAnswerValue(JToken answer)
        {
            if (answer?.Type == JTokenType.Integer || answer?.Type == JTokenType.Float)
                return decimal.TryParse(answer.ToString(Formatting.None), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _);
            return answer?.Type == JTokenType.Boolean ||
                (answer?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)answer));
        }
    }
}
