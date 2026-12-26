using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using HtmlAgilityPack;

namespace itexam_v2.Helpers.Security
{
    /// <summary>
    /// Ordinary teacher-authored rich text in the application's origin, not sandboxed interactive lessons.
    /// Rebuild only known HTML elements and explicitly allowed attributes from parsed input.
    /// Never return original markup, including on parse/size failure. No SVG, script, active embeds or event handlers.
    /// </summary>
    public static class RichTextHtml
    {
        public const int MaxLength = 4 * 1024 * 1024;
        private const int MaxDepth = 96;
        private const int MaxNodes = 50000;
        private static readonly HashSet<string> Elements = Set(
            "a abbr audio b blockquote br caption cite code col colgroup dd del div dl dt em figcaption figure h1 h2 h3 h4 h5 h6 hr i img ins kbd li mark ol p pre q s samp small source span strong sub sup table tbody td th thead tfoot tr u ul var video");
        private static readonly HashSet<string> VoidElements = Set("br col hr img source");
        // Foreign content, raw-text elements and active content must be dropped with descendants.
        private static readonly HashSet<string> DropSubtree = Set(
            "script style iframe object embed svg math form template noscript noembed noframes frame frameset xmp plaintext textarea title head base meta link input button select option");
        private static readonly HashSet<string> StyleProperties = Set(
            "background-color color font-family font-size font-style font-weight text-align text-decoration text-decoration-line vertical-align width height max-width min-width padding padding-left padding-right padding-top padding-bottom margin margin-left margin-right margin-top margin-bottom border border-width border-style border-color border-collapse border-spacing list-style-type line-height white-space");
        private static readonly Regex SimpleCssValue = new Regex(@"^[a-zA-Z0-9#, .%+\-'\""\s]+$", RegexOptions.CultureInvariant);
        private static readonly Regex ColorFunction = new Regex(@"^rgba?\(\s*[0-9.%,\s]+\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RasterDataUrl = new Regex(@"^data:image/(?:png|jpe?g|gif|webp|bmp|avif);base64,[A-Za-z0-9+/]+={0,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LengthValue = new Regex(@"^\d{1,4}(?:\.\d{1,2})?%?$", RegexOptions.CultureInvariant);
        private static HashSet<string> Set(string names) => new HashSet<string>(names.Split(' '), StringComparer.OrdinalIgnoreCase);

        public static string Sanitize(string html)
        {
            return TrySanitize(html, out string cleaned) ? cleaned : "[Nội dung HTML quá lớn hoặc không hợp lệ; cần kiểm tra.]";
        }

        public static bool TrySanitize(string html, out string cleaned)
        {
            cleaned = string.Empty;
            if (string.IsNullOrWhiteSpace(html))
                return true;
            if (html.Length > MaxLength)
                return false;
            try
            {
                var document = new HtmlDocument { OptionMaxNestedChildNodes = MaxDepth };
                document.LoadHtml(html);
                var output = new StringBuilder(Math.Min(html.Length, 65536));
                int count = 0;
                if (!AppendChildren(document.DocumentNode, output, 0, ref count) || output.Length > MaxLength)
                    return false;
                cleaned = output.ToString();
                return true;
            }
            catch (Exception)
            {
                // Malformed or too deeply nested legacy content is not rendered in the app origin.
                return false;
            }
        }

        private static bool AppendChildren(HtmlNode parent, StringBuilder output, int depth, ref int count)
        {
            if (depth >= MaxDepth) return false;
            foreach (var child in parent.ChildNodes)
            {
                if (++count > MaxNodes || output.Length > MaxLength) return false;
                if (child.NodeType == HtmlNodeType.Text)
                {
                    AppendText(output, child.InnerText);
                    continue;
                }
                if (child.NodeType != HtmlNodeType.Element)
                    continue;
                if (child.Name.Equals("math", StringComparison.OrdinalIgnoreCase))
                {
                    // Keep formula text visible, not active foreign-namespace markup.
                    AppendText(output, child.InnerText);
                    continue;
                }
                if (DropSubtree.Contains(child.Name))
                    continue;
                string tag = child.Name.ToLowerInvariant();
                bool allowed = Elements.Contains(tag);
                if (allowed)
                {
                    output.Append('<').Append(tag);
                    AppendAttributes(child, tag, output);
                    output.Append('>');
                    if (VoidElements.Contains(tag)) continue;
                }
                if (!AppendChildren(child, output, depth + 1, ref count)) return false;
                if (allowed) output.Append("</").Append(tag).Append('>');
            }
            return true;
        }

        private static void AppendText(StringBuilder output, string text) =>
            output.Append(HttpUtility.HtmlDecode(text).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\0", "\uFFFD"));

        private static void AppendAttributes(HtmlNode node, string tag, StringBuilder output)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attribute in node.Attributes)
            {
                string name = attribute.Name.ToLowerInvariant();
                if (!seen.Add(name)) continue;
                string value = HttpUtility.HtmlDecode(attribute.Value ?? string.Empty);
                if (name == "title" || (name == "alt" && tag == "img"))
                    Attr(output, name, value);
                else if (name == "style")
                {
                    string style = SafeStyle(value);
                    if (style.Length > 0) Attr(output, name, style);
                }
                else if ((name == "href" && tag == "a" && SafeUrl(value, false, true)) ||
                    (name == "src" && (tag == "img" || tag == "audio" || tag == "video" || tag == "source") &&
                    SafeUrl(value, tag == "img", false)) ||
                    (name == "poster" && tag == "video" && SafeUrl(value, true, false)))
                    Attr(output, name, value.Trim());
                else if ((name == "width" || name == "height") && LengthValue.IsMatch(value))
                    Attr(output, name, value);
                else if ((name == "colspan" || name == "rowspan" || name == "start" || name == "span") &&
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 && n <= 1000)
                    Attr(output, name, n.ToString(CultureInfo.InvariantCulture));
                else if (name == "scope" && (tag == "td" || tag == "th") && Set("row col rowgroup colgroup").Contains(value))
                    Attr(output, name, value);
                else if (name == "reversed" && tag == "ol")
                    output.Append(" reversed");
                else if (name == "type" && tag == "source" && Regex.IsMatch(value, @"^(?:audio|video)/[a-zA-Z0-9.+-]+$"))
                    Attr(output, name, value);
            }
            if (tag == "a") output.Append(" rel=\"noopener noreferrer\"");
            if (tag == "audio" || tag == "video") output.Append(" controls preload=\"none\"");
            if (tag == "img") output.Append(" loading=\"lazy\" decoding=\"async\" referrerpolicy=\"no-referrer\"");
        }

        private static void Attr(StringBuilder output, string name, string value) =>
            output.Append(' ').Append(name).Append("=\"").Append(HttpUtility.HtmlAttributeEncode(value)).Append('"');

        private static bool SafeUrl(string raw, bool allowRaster, bool allowMail)
        {
            string value = raw.Trim();
            if (value.Length == 0 || value.Any(c => char.IsControl(c) || c == '\\' || c == '\uFFFD'))
                return false;
            if (allowRaster && value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return RasterDataUrl.IsMatch(value);
            if (value.StartsWith("/", StringComparison.Ordinal))
                return !value.StartsWith("//", StringComparison.Ordinal);
            if (Uri.TryCreate(value, UriKind.Absolute, out var absolute))
                return absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps ||
                    (allowMail && absolute.Scheme == Uri.UriSchemeMailto);
            // Permit ordinary relative asset paths/fragments, never a protocol-relative or ambiguous scheme.
            return !value.StartsWith("//", StringComparison.Ordinal) && value.IndexOf(':') < 0 &&
                Uri.TryCreate(value, UriKind.Relative, out _);
        }

        private static string SafeStyle(string input)
        {
            if (input.Length > 4096) return string.Empty;
            var safe = new List<string>();
            foreach (string declaration in input.Split(';'))
            {
                int colon = declaration.IndexOf(':');
                if (colon < 1) continue;
                string name = declaration.Substring(0, colon).Trim().ToLowerInvariant();
                string value = declaration.Substring(colon + 1).Trim();
                if (StyleProperties.Contains(name) && value.Length > 0 && value.Length <= 256 &&
                    (SimpleCssValue.IsMatch(value) || ((name == "color" || name.EndsWith("-color", StringComparison.Ordinal)) && ColorFunction.IsMatch(value))))
                    safe.Add(name + ":" + value);
            }
            return string.Join("; ", safe);
        }
    }
}
