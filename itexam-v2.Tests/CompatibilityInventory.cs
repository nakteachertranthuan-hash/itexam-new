using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Web;
using HtmlAgilityPack;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;

namespace itexam_v2.Tests
{
    /// <summary>
    /// Optional diagnostic only: exact sanitizer compatibility on a frozen, authorized restored
    /// private LocalDB copy. Never connects to hosting, emits raw content/IDs, repairs rows or writes.
    /// Interactive/video packages are counted by lesson type only, not read or sanitized.
    /// </summary>
    internal static class CompatibilityInventory
    {
        private const int MaxOccurrences = 250000;
        private const long MaxAggregateChars = 512L * 1024 * 1024;
        private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

        [Flags]
        internal enum Reason
        {
            None = 0, Oversized = 1, ParseOrLimit = 2, MathMl = 4, Svg = 8, FrameEmbed = 16,
            ActiveMarkup = 32, EventAttribute = 64, ElementLoss = 128, TextChanged = 256,
            UrlChanged = 512, StyleChanged = 1024, OtherAttributeLoss = 2048
        }
        private static readonly KeyValuePair<Reason, string>[] Reasons =
        {
            Pair(Reason.Oversized, "oversized"), Pair(Reason.ParseOrLimit, "parse_or_limit"),
            Pair(Reason.MathMl, "mathml"), Pair(Reason.Svg, "svg"), Pair(Reason.FrameEmbed, "frame_embed"),
            Pair(Reason.ActiveMarkup, "active_markup"), Pair(Reason.EventAttribute, "event_attr"),
            Pair(Reason.ElementLoss, "element_loss"), Pair(Reason.TextChanged, "text_changed"),
            Pair(Reason.UrlChanged, "url_changed"), Pair(Reason.StyleChanged, "style_changed"),
            Pair(Reason.OtherAttributeLoss, "other_attr_loss")
        };
        private static KeyValuePair<Reason, string> Pair(Reason reason, string name) => new KeyValuePair<Reason, string>(reason, name);

        internal sealed class Assessment
        {
            internal bool Blank;
            internal bool ByteChanged;
            internal Reason Review;
        }
        private sealed class Bucket
        {
            internal long Total, Blank, ByteChanged, NormalizedOnly, Review;
            internal long[] ReasonsCount = new long[Reasons.Length];
            internal void Add(Assessment item)
            {
                Total++;
                if (item.Blank) Blank++;
                if (item.ByteChanged) ByteChanged++;
                if (item.Review != Reason.None) Review++;
                else if (item.ByteChanged) NormalizedOnly++;
                for (int i = 0; i < Reasons.Length; i++)
                    if ((item.Review & Reasons[i].Key) != 0) ReasonsCount[i]++;
            }
            internal void Print(string bucket)
            {
                Console.Write("markup " + bucket + " total=" + Total + " blank=" + Blank + " byte_changed=" + ByteChanged +
                    " normalized_only=" + NormalizedOnly + " review=" + Review);
                for (int i = 0; i < Reasons.Length; i++) Console.Write(" " + Reasons[i].Value + "=" + ReasonsCount[i]);
                Console.WriteLine();
            }
        }

        internal static int Run(bool includeKeys)
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("ITEXAM_COMPATIBILITY_MODE"),
                "RESTORED_COPY_ONLY", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Compatibility inventory requires explicit RESTORED_COPY_ONLY marker; no connection opened.");
                return 1;
            }
            int keys = includeKeys ? QuestionKeyInventory.Run() : 0;
            if (keys == 1) { Console.WriteLine("Compatibility gate=FAILED (key inventory incomplete)."); return 1; }
            int markup = RunMarkup();
            int exit = markup == 1 ? 1 : markup == 2 || keys == 2 ? 2 : 0;
            Console.WriteLine("Compatibility gate=" + (exit == 0 ? "NO_FLAGGED_REVIEW" : exit == 2 ? "HOLD" : "FAILED") +
                "; no writes or repairs. Not proof of visual equivalence or release approval.");
            return exit;
        }

        private static int RunMarkup()
        {
            try
            {
                var counts = new SortedDictionary<string, Bucket>(StringComparer.Ordinal);
                var exempt = new SortedDictionary<string, long>(StringComparer.Ordinal);
                long occurrences = 0, characters = 0, unknownLessonTypes = 0;
                var timer = Stopwatch.StartNew();
                using (var conn = QuestionKeyInventory.OpenGuardedConnection())
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 240;
                        // Field instances, not distinct questions: each historical snapshot can
                        // differ. No student/attempt ID, response, grade, or package HTML selected.
                        cmd.CommandText = @"SELECT CAST(1 AS int), QuestionType, CAST(IsActive AS int), ContentHtml FROM dbo.Questions
UNION ALL SELECT CAST(2 AS int), QuestionType, CAST(IsActive AS int), ExplanationHtml FROM dbo.Questions
UNION ALL SELECT CAST(3 AS int), a.QuestionTypeAtStart, t.Status, a.ContentHtmlAtStart
    FROM dbo.ExamAttemptAnswers a JOIN dbo.ExamAttempts t ON t.Id=a.AttemptId
    WHERE a.QuestionTypeAtStart IS NOT NULL AND t.VoidedAtUtc IS NULL
UNION ALL SELECT CAST(4 AS int), a.QuestionTypeAtStart, t.Status, a.ExplanationHtmlAtStart
    FROM dbo.ExamAttemptAnswers a JOIN dbo.ExamAttempts t ON t.Id=a.AttemptId
    WHERE a.QuestionTypeAtStart IS NOT NULL AND t.VoidedAtUtc IS NULL
UNION ALL SELECT CAST(5 AS int), ContentType, CAST(IsPublished AS int), ContentHtml
    FROM dbo.Lessons WHERE ContentType=@rich
UNION ALL SELECT CAST(6 AS int), AppType, CAST(IsPublished AS int), InstructionsHtml FROM dbo.PracticeTopics;";
                        cmd.Parameters.Add("@rich", SqlDbType.Int).Value = (int)LessonContentType.RichText;
                        using (var reader = cmd.ExecuteReader(CommandBehavior.SequentialAccess))
                        {
                            while (reader.Read())
                            {
                                int surface = reader.GetInt32(0);
                                int type = reader.IsDBNull(1) ? -1 : reader.GetInt32(1);
                                int scope = reader.GetInt32(2);
                                string raw = QuestionKeyInventory.ReadBounded(reader, 3, RichTextHtml.MaxLength, out bool oversized);
                                occurrences++;
                                characters += raw?.Length ?? 0;
                                if (occurrences > MaxOccurrences || characters > MaxAggregateChars || timer.Elapsed > MaxDuration)
                                    throw new InvalidOperationException();
                                string bucket = Surface(surface) + " type=" + type.ToString(CultureInfo.InvariantCulture) +
                                    " scope=" + scope.ToString(CultureInfo.InvariantCulture);
                                if (!counts.TryGetValue(bucket, out var entry)) counts[bucket] = entry = new Bucket();
                                entry.Add(Inspect(raw, oversized));
                            }
                        }
                    }
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 90;
                        // Do not select ContentHtml for non-rich lessons or read LessonInteractivePackages at all.
                        cmd.CommandText = @"SELECT ContentType, CAST(IsPublished AS int), COUNT_BIG(*)
FROM dbo.Lessons WHERE ContentType<>@rich OR ContentType IS NULL
GROUP BY ContentType, IsPublished;";
                        cmd.Parameters.Add("@rich", SqlDbType.Int).Value = (int)LessonContentType.RichText;
                        using (var reader = cmd.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                int type = reader.IsDBNull(0) ? -1 : reader.GetInt32(0);
                                int published = reader.GetInt32(1);
                                long count = reader.GetInt64(2);
                                bool known = type == (int)LessonContentType.InteractiveHtml || type == (int)LessonContentType.Video;
                                string bucket = (known ? "lesson_exempt" : "lesson_unknown_type_hold") + " type=" + type +
                                    " scope=" + published;
                                exempt[bucket] = count;
                                if (!known) unknownLessonTypes += count;
                            }
                        }
                    }
                }
                long review = 0;
                foreach (var b in counts) { b.Value.Print(b.Key); review += b.Value.Review; }
                foreach (var b in exempt) Console.WriteLine(b.Key + " count=" + b.Value + " content_read=0");
                Console.WriteLine("markup total_field_occurrences=" + occurrences + " review_field_occurrences=" + review +
                    " unknown_lesson_types=" + unknownLessonTypes + "; no content, identifiers, keys or answers emitted.");
                return review + unknownLessonTypes == 0 ? 0 : 2;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Markup inventory failed closed (scope/schema/size/time/read error). No complete compatibility finding; no raw content emitted.");
                return 1;
            }
        }

        private static string Surface(int value)
        {
            switch (value)
            {
                case 1: return "question_content";
                case 2: return "question_explanation";
                case 3: return "snapshot_content";
                case 4: return "snapshot_explanation";
                case 5: return "lesson_rich_content";
                case 6: return "practice_instructions";
                default: throw new InvalidOperationException();
            }
        }

        internal static Assessment Inspect(string raw, bool oversized = false)
        {
            if (oversized || (raw != null && raw.Length > RichTextHtml.MaxLength))
                return new Assessment { Review = Reason.Oversized };
            if (string.IsNullOrWhiteSpace(raw))
                return new Assessment { Blank = true, ByteChanged = !string.IsNullOrEmpty(raw) };
            if (!RichTextHtml.TrySanitize(raw, out string safe)) return new Assessment { Review = Reason.ParseOrLimit };
            var result = new Assessment { ByteChanged = !string.Equals(raw, safe, StringComparison.Ordinal) };
            if (!result.ByteChanged) return result;
            try
            {
                var original = Summary.Read(raw);
                var cleaned = Summary.Read(safe);
                result.Review = original.Features;
                if (!ContainsAll(cleaned.Elements, original.Elements)) result.Review |= Reason.ElementLoss;
                if (!string.Equals(original.Text, cleaned.Text, StringComparison.Ordinal)) result.Review |= Reason.TextChanged;
                if (!ContainsAll(cleaned.Urls, original.Urls)) result.Review |= Reason.UrlChanged;
                if (!ContainsAll(cleaned.Styles, original.Styles)) result.Review |= Reason.StyleChanged;
                if (!ContainsAll(cleaned.Attributes, original.Attributes)) result.Review |= Reason.OtherAttributeLoss;
            }
            catch (Exception)
            {
                result.Review |= Reason.ParseOrLimit;
            }
            return result;
        }

        private static bool ContainsAll(Dictionary<string, int> actual, Dictionary<string, int> expected) =>
            expected.All(p => actual.TryGetValue(p.Key, out int count) && count >= p.Value);

        private sealed class Summary
        {
            internal readonly Dictionary<string, int> Elements = new Dictionary<string, int>(StringComparer.Ordinal);
            internal readonly Dictionary<string, int> Urls = new Dictionary<string, int>(StringComparer.Ordinal);
            internal readonly Dictionary<string, int> Styles = new Dictionary<string, int>(StringComparer.Ordinal);
            internal readonly Dictionary<string, int> Attributes = new Dictionary<string, int>(StringComparer.Ordinal);
            internal Reason Features;
            internal string Text;
            private static readonly HashSet<string> Active = new HashSet<string>(
                "script style form template noscript noembed noframes frameset xmp plaintext textarea title head base meta link input button select option".Split(' '),
                StringComparer.OrdinalIgnoreCase);
            private static readonly HashSet<string> UrlNames = new HashSet<string>(
                "href src poster srcset action formaction data xlink:href".Split(' '), StringComparer.OrdinalIgnoreCase);
            // Automatic safe policy attributes are not a substantive authoring/content loss by themselves.
            private static readonly HashSet<string> AutoAttributes = new HashSet<string>(
                "rel loading decoding referrerpolicy controls preload".Split(' '), StringComparer.OrdinalIgnoreCase);
            private static void Add(Dictionary<string, int> map, string key)
            {
                map.TryGetValue(key, out int count); map[key] = count + 1;
            }

            internal static Summary Read(string html)
            {
                var d = new HtmlDocument { OptionMaxNestedChildNodes = 96 };
                d.LoadHtml(html);
                var s = new Summary { Text = HttpUtility.HtmlDecode(d.DocumentNode.InnerText ?? string.Empty) };
                var pending = new Stack<HtmlNode>();
                pending.Push(d.DocumentNode);
                int visited = 0, attributes = 0;
                while (pending.Count != 0)
                {
                    var node = pending.Pop();
                    if (++visited > 100000) throw new InvalidOperationException();
                    foreach (var child in node.ChildNodes) pending.Push(child);
                    if (node.NodeType != HtmlNodeType.Element) continue;
                    string name = node.Name.ToLowerInvariant();
                    Add(s.Elements, name);
                    if (name == "math" || name.EndsWith(":math", StringComparison.Ordinal)) s.Features |= Reason.MathMl;
                    if (name == "svg" || name.EndsWith(":svg", StringComparison.Ordinal)) s.Features |= Reason.Svg;
                    if (name == "iframe" || name == "frame" || name == "object" || name == "embed") s.Features |= Reason.FrameEmbed;
                    if (Active.Contains(name)) s.Features |= Reason.ActiveMarkup;
                    foreach (var attribute in node.Attributes)
                    {
                        if (++attributes > 200000) throw new InvalidOperationException();
                        string key = attribute.Name.ToLowerInvariant();
                        string value = HttpUtility.HtmlDecode(attribute.Value ?? string.Empty);
                        if (key.StartsWith("on", StringComparison.Ordinal)) s.Features |= Reason.EventAttribute;
                        if (UrlNames.Contains(key)) Add(s.Urls, name + "\0" + key + "\0" + value.Trim());
                        else if (key == "style")
                        {
                            foreach (string declaration in value.Split(';'))
                            {
                                string trimmed = declaration.Trim();
                                if (trimmed.Length == 0) continue;
                                int colon = trimmed.IndexOf(':');
                                string normalized = colon < 1 ? trimmed :
                                    trimmed.Substring(0, colon).Trim().ToLowerInvariant() + ":" + trimmed.Substring(colon + 1).Trim();
                                Add(s.Styles, name + "\0" + normalized);
                            }
                        }
                        else if (!AutoAttributes.Contains(key)) Add(s.Attributes, name + "\0" + key + "\0" + value);
                    }
                }
                return s;
            }
        }
    }
}
