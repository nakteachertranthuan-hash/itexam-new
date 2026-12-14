using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using HtmlAgilityPack;
using itexam_v2.Common.Enums;

namespace itexam_v2.Services.Practices
{
    internal static class PracticeOriginalPreview
    {
        internal const string PdfMimeType = "application/pdf";
        internal const string HtmlArchiveMimeType = "application/zip";

        private const int MaxArchiveBytes = 10 * 1024 * 1024;
        private const int MaxHtmlBytes = 3 * 1024 * 1024;
        private const int MaxImageBytes = 1024 * 1024;
        private const int MaxInlineImageBytes = 6 * 1024 * 1024;
        private const int MaxEntries = 128;
        private const int MaxDepth = 96;

        private static readonly HashSet<string> Elements = new HashSet<string>
        {
            "article", "section", "div", "span", "p", "br", "hr", "h1", "h2", "h3",
            "h4", "h5", "h6", "b", "strong", "em", "i", "u", "s", "sub", "sup", "ol",
            "ul", "li", "dl", "dt", "dd", "blockquote", "pre", "code", "table", "caption",
            "thead", "tbody", "tfoot", "tr", "td", "th"
        };

        private static readonly HashSet<string> DropSubtree = new HashSet<string>
        {
            "head", "script", "style", "iframe", "object", "embed", "svg", "math",
            "template", "noscript", "form", "button", "textarea", "select", "frame",
            "frameset", "audio", "video", "canvas"
        };

        internal static string GetExportMimeType(WorkspaceAppType appType, bool pdf)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleDocs:
                case WorkspaceAppType.GoogleSheets:
                    return pdf ? PdfMimeType : HtmlArchiveMimeType;
                case WorkspaceAppType.GoogleSlides:
                    return PdfMimeType;
                default:
                    return null;
            }
        }

        internal static bool CanOpenInGoogle(WorkspaceAppType appType) => appType == WorkspaceAppType.GoogleSlides;

        internal const string ContentPolicy =
            "default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";

        internal static string RenderArchive(Stream source, bool sheetsStyle = false)
        {
            if (!source.CanSeek || source.Length > MaxArchiveBytes)
            {
                throw new InvalidDataException("Invalid preview archive size.");
            }

            var bytesToRead = new byte[(int)source.Length];
            source.Position = 0;
            for (int offset = 0; offset < bytesToRead.Length;)
            {
                int read = source.Read(bytesToRead, offset, bytesToRead.Length - offset);
                if (read == 0)
                    throw new InvalidDataException("Incomplete preview archive.");
                offset += read;
            }

            SanitizeZipNames(bytesToRead);
            using (var archive = new ZipArchive(new MemoryStream(bytesToRead, writable: false), ZipArchiveMode.Read))
            {
                if (archive.Entries.Count > MaxEntries)
                {
                    throw new InvalidDataException("Too many preview archive entries.");
                }

                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                foreach (var entry in archive.Entries)
                {
                    string name = entry.FullName;
                    if (name.EndsWith("/", StringComparison.Ordinal) || name.EndsWith("\\", StringComparison.Ordinal) ||
                        !TryNormalizeArchivePath("", name, out var path))
                    {
                        continue;
                    }

                    if (entries.ContainsKey(path))
                    {
                        throw new InvalidDataException("Duplicate preview archive entry.");
                    }

                    entries.Add(path, entry);
                }

                var pages = entries.Where(pair => pair.Key.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)).ToList();
                if (pages.Count == 0)
                {
                    throw new InvalidDataException("Missing HTML page in preview archive.");
                }

                var output = new StringBuilder("<!doctype html><html lang=\"vi\"><head><meta charset=\"utf-8\">" +
                    "<meta http-equiv=\"Content-Security-Policy\" content=\"" + ContentPolicy + "\">" +
                    "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                    "<title>Bản xem bài thực hành</title><style>body{font:16px/1.55 system-ui,sans-serif;" +
                    "margin:24px;color:#172033;background:#fff;overflow-wrap:anywhere}img{max-width:100%;height:auto}" +
                    "table{border-collapse:collapse}td,th{border:1px solid #ced5df;padding:4px 8px}" +
                    "h2.sheet{border-bottom:1px solid #ced5df;padding-bottom:8px}pre{white-space:pre-wrap}");
                if (sheetsStyle)
                {
                    output.Append("body{margin:12px;font:13px Arial,sans-serif}td,th{border-color:#dadce0;" +
                        "min-width:42px;padding:3px 6px;white-space:pre-wrap}th,thead td{background:#f1f3f4;color:#444746}" +
                        "thead{position:sticky;top:0}h2.sheet{width:fit-content;padding:6px 12px;margin:12px 0 6px;" +
                        "background:#e6f4ea;color:#137333;font-size:13px;border-bottom:2px solid #1e8e3e}");
                }
                output.Append("</style></head><body>");
                int remainingHtml = MaxHtmlBytes;
                int remainingImages = MaxInlineImageBytes;
                foreach (var page in pages)
                {
                    var bytes = ReadEntry(page.Value, remainingHtml);
                    remainingHtml -= bytes.Length;
                    var document = new HtmlDocument { OptionMaxNestedChildNodes = MaxDepth };
                    document.LoadHtml(Encoding.UTF8.GetString(bytes));
                    if (pages.Count > 1)
                    {
                        string name = page.Key.Substring(page.Key.LastIndexOf('/') + 1);
                        output.Append("<h2 class=\"sheet\">").Append(HttpUtility.HtmlEncode(
                            name.Substring(0, name.LastIndexOf('.')))).Append("</h2>");
                    }

                    var body = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
                    AppendChildren(body, output, entries, page.Key, 0, ref remainingImages);
                }

                return output.Append("</body></html>").ToString();
            }
        }

        private static void SanitizeZipNames(byte[] bytes)
        {
            const int eocdSize = 22;
            const int directoryHeaderSize = 46;
            const int localHeaderSize = 30;
            int end = bytes.Length - eocdSize;
            int searchLimit = Math.Max(0, end - ushort.MaxValue);
            for (; end >= searchLimit; end--)
            {
                if (ReadZipUInt32(bytes, end) == 0x06054b50 &&
                    ReadZipUInt16(bytes, end + 20) == bytes.Length - end - eocdSize)
                    break;
            }

            if (end < searchLimit)
                throw new InvalidDataException("Missing preview ZIP end record.");

            int count = ReadZipUInt16(bytes, end + 10);
            uint directorySize = ReadZipUInt32(bytes, end + 12);
            uint directoryOffset = ReadZipUInt32(bytes, end + 16);
            if (count > MaxEntries || ReadZipUInt16(bytes, end + 4) != 0 ||
                ReadZipUInt16(bytes, end + 6) != 0 || ReadZipUInt16(bytes, end + 8) != count ||
                (long)directoryOffset + directorySize != end)
                throw new InvalidDataException("Invalid preview ZIP directory.");

            int directoryStart = (int)directoryOffset;
            int central = directoryStart;
            var localHeaders = new HashSet<uint>();
            for (int i = 0; i < count; i++)
            {
                if (central > end - directoryHeaderSize || ReadZipUInt32(bytes, central) != 0x02014b50)
                    throw new InvalidDataException("Invalid preview ZIP directory entry.");

                int nameLength = ReadZipUInt16(bytes, central + 28);
                int centralName = central + directoryHeaderSize;
                int next = centralName + nameLength + ReadZipUInt16(bytes, central + 30) +
                    ReadZipUInt16(bytes, central + 32);
                uint localOffset = ReadZipUInt32(bytes, central + 42);
                if (nameLength == 0 || next > end || ReadZipUInt16(bytes, central + 34) != 0 ||
                    (long)localOffset + localHeaderSize + nameLength > directoryStart ||
                    !localHeaders.Add(localOffset))
                    throw new InvalidDataException("Invalid preview ZIP entry offsets.");

                int local = (int)localOffset;
                int localName = local + localHeaderSize;
                uint compressedSize = ReadZipUInt32(bytes, central + 20);
                if (ReadZipUInt32(bytes, local) != 0x04034b50 ||
                    ReadZipUInt16(bytes, local + 26) != nameLength ||
                    (long)localName + nameLength + ReadZipUInt16(bytes, local + 28) + compressedSize > directoryStart)
                    throw new InvalidDataException("Invalid preview ZIP local entry.");

                for (int j = 0; j < nameLength; j++)
                {
                    byte value = bytes[centralName + j];
                    if (value != bytes[localName + j])
                        throw new InvalidDataException("Mismatched preview ZIP entry names.");
                    if (IsInvalidZipNameCharacter((char)value))
                        bytes[centralName + j] = bytes[localName + j] = (byte)'_';
                }
                central = next;
            }

            if (central != end)
                throw new InvalidDataException("Invalid preview ZIP directory size.");
        }

        private static int ReadZipUInt16(byte[] bytes, int offset) =>
            bytes[offset] | (bytes[offset + 1] << 8);

        private static uint ReadZipUInt32(byte[] bytes, int offset) =>
            (uint)ReadZipUInt16(bytes, offset) | ((uint)ReadZipUInt16(bytes, offset + 2) << 16);

        private static bool IsInvalidZipNameCharacter(char value) =>
            value < ' ' || "\"<>|:*?".IndexOf(value) >= 0;

        private static void AppendChildren(HtmlNode parent, StringBuilder output,
            IDictionary<string, ZipArchiveEntry> entries, string page, int depth, ref int remainingImages)
        {
            if (depth >= MaxDepth)
            {
                throw new InvalidDataException("Preview markup is nested too deeply.");
            }

            foreach (var child in parent.ChildNodes)
            {
                if (child.NodeType == HtmlNodeType.Text)
                {
                    output.Append(HttpUtility.HtmlEncode(HtmlEntity.DeEntitize(child.InnerText)));
                    continue;
                }

                if (child.NodeType != HtmlNodeType.Element || DropSubtree.Contains(child.Name))
                {
                    continue;
                }

                if (child.Name == "img")
                {
                    AppendImage(child, output, entries, page, ref remainingImages);
                    continue;
                }

                bool allowed = Elements.Contains(child.Name);
                if (allowed)
                {
                    output.Append('<').Append(child.Name);
                    if (child.Name == "td" || child.Name == "th")
                    {
                        AppendSpan(child, "colspan", output);
                        AppendSpan(child, "rowspan", output);
                    }

                    output.Append('>');
                }

                if (child.Name != "br" && child.Name != "hr")
                {
                    AppendChildren(child, output, entries, page, depth + 1, ref remainingImages);
                    if (allowed)
                    {
                        output.Append("</").Append(child.Name).Append('>');
                    }
                }
            }
        }

        private static void AppendSpan(HtmlNode cell, string attribute, StringBuilder output)
        {
            if (int.TryParse(cell.GetAttributeValue(attribute, ""), NumberStyles.None,
                CultureInfo.InvariantCulture, out int value) && value > 1 && value <= 1000)
            {
                output.Append(' ').Append(attribute).Append("=\"").Append(value).Append('"');
            }
        }

        private static void AppendImage(HtmlNode node, StringBuilder output,
            IDictionary<string, ZipArchiveEntry> entries, string page, ref int remainingImages)
        {
            string src = HtmlEntity.DeEntitize(node.GetAttributeValue("src", ""));
            int limit = Math.Min(MaxImageBytes, remainingImages);
            byte[] bytes = null;
            if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                int comma = src.IndexOf(',');
                if (comma >= 0 && src.Substring(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) &&
                    src.Length - comma - 1 <= ((limit + 2) / 3) * 4)
                {
                    try { bytes = Convert.FromBase64String(src.Substring(comma + 1)); }
                    catch (FormatException) { }
                }
            }
            else if (TryResolvePath(page, src, out var path) &&
                entries.TryGetValue(path, out var image) && image.Length <= limit)
            {
                bytes = ReadEntry(image, limit);
            }

            if (bytes == null || bytes.Length > limit)
            {
                return;
            }

            string mimeType = GetImageMimeType(bytes);
            if (mimeType != null)
            {
                remainingImages -= bytes.Length;
                output.Append("<img alt=\"").Append(HttpUtility.HtmlAttributeEncode(
                    HtmlEntity.DeEntitize(node.GetAttributeValue("alt", "")))).Append("\" src=\"data:")
                    .Append(mimeType).Append(";base64,").Append(Convert.ToBase64String(bytes)).Append("\">");
            }
        }

        private static string GetImageMimeType(byte[] bytes)
        {
            if (bytes.Length < 12) return null;
            if (bytes[0] == 137 && Encoding.ASCII.GetString(bytes, 1, 3) == "PNG" &&
                bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10) return "image/png";
            if (bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255) return "image/jpeg";
            string signature = Encoding.ASCII.GetString(bytes, 0, 6);
            if (signature == "GIF87a" || signature == "GIF89a") return "image/gif";
            if (Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" &&
                Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return "image/webp";
            return null;
        }

        private static bool TryResolvePath(string page, string relative, out string path)
        {
            path = null;
            if (string.IsNullOrEmpty(relative) || relative.Length > 1024 ||
                Regex.IsMatch(relative, @"[?#]|^\s*[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase))
            {
                return false;
            }

            string decoded = Uri.UnescapeDataString(relative);
            string sanitized = new string(decoded.Select(c => IsInvalidZipNameCharacter(c) ? '_' : c).ToArray());
            return TryNormalizeArchivePath(page, sanitized, out path);
        }

        private static bool TryNormalizeArchivePath(string page, string relative, out string path)
        {
            path = null;
            relative = relative.Replace('\\', '/');
            if (relative.Length > 1024 || relative.StartsWith("/", StringComparison.Ordinal) ||
                Regex.IsMatch(relative, @"[\x00-\x1f]"))
            {
                return false;
            }

            var parts = page.Split('/').Take(page.Count(c => c == '/')).ToList();
            foreach (string part in relative.Split('/'))
            {
                if (part == "." || part.Length == 0) continue;
                if (part == "..")
                {
                    if (parts.Count == 0) return false;
                    parts.RemoveAt(parts.Count - 1);
                }
                else
                {
                    parts.Add(part);
                }
            }

            path = string.Join("/", parts);
            return path.Length != 0;
        }

        private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
        {
            if (entry.Length > limit)
            {
                throw new InvalidDataException("Preview archive entry exceeds the size limit.");
            }

            using (var input = entry.Open())
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                int count;
                while ((count = input.Read(chunk, 0, chunk.Length)) != 0)
                {
                    if (buffer.Length + count > limit)
                    {
                        throw new InvalidDataException("Preview archive entry exceeds the size limit.");
                    }

                    buffer.Write(chunk, 0, count);
                }

                return buffer.ToArray();
            }
        }
    }
}
