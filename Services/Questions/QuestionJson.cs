using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using itexam_v2.Common.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Questions
{
    /// <summary>
    /// Bound JSON before allocating typed payloads or writing answers. No type metadata, ambiguous duplicate keys,
    /// prototype-like property names, coerced numeric/boolean strings, or arbitrary nested student objects.
    /// Keep the client's original bytes for revision/CAS equality; validation never rewrites an answer.
    /// </summary>
    internal static class QuestionJson
    {
        internal const int MaxAnswerLength = 64 * 1024;
        internal const int MaxOptionsLength = 128 * 1024;
        internal const int MaxBatchAnswers = 500;
        internal const int MaxBatchCharacters = 1024 * 1024;
        private const int MaxItems = 128;
        private const int MaxNodes = 4096;
        private const int MaxString = 8192;
        private const int MaxId = 128;
        private static readonly HashSet<string> ForbiddenKeys = new HashSet<string>(
            new[] { "__proto__", "prototype", "constructor", "$type", "$ref", "$id", "$values" }, StringComparer.OrdinalIgnoreCase);

        internal static bool TryReadObject(string json, int maximumLength, out JObject result) =>
            TryReadBoundedObject(json, maximumLength, strict: true, out result);

        private static bool TryReadBoundedObject(string json, int maximumLength, bool strict, out JObject result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(json) || json.Length > maximumLength ||
                (strict && !new StrictJsonSyntax(json).IsObject()))
                return false;
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json))
                { DateParseHandling = DateParseHandling.None, MaxDepth = 8 })
                {
                    var parsed = JObject.Load(reader, new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                        CommentHandling = strict ? CommentHandling.Load : CommentHandling.Ignore
                    });
                    int nodes = 0;
                    if (reader.Read() || !ValidTree(parsed, ref nodes))
                        return false;
                    result = parsed;
                    return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // Lesson quiz root arrays use the same bounded lexical and tree validation as exam
        // answer objects, without changing the existing object reader or grading contracts.
        internal static bool TryReadArray(string json, int maximumLength, bool strict, out JArray result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(json) || json.Length > maximumLength ||
                (strict && !new StrictJsonSyntax(json).IsArray())) return false;
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json))
                { DateParseHandling = DateParseHandling.None, MaxDepth = 8 })
                {
                    var parsed = JArray.Load(reader, new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                        CommentHandling = strict ? CommentHandling.Load : CommentHandling.Ignore
                    });
                    int nodes = 0;
                    if (reader.Read() || !ValidTree(parsed, ref nodes)) return false;
                    result = parsed;
                    return true;
                }
            }
            catch (JsonException) { return false; }
        }

        // Json.NET accepts comments, single quotes, unquoted property names and trailing commas.
        // This bounded, allocation-free lexical/structural check rejects those extensions before loading.
        private sealed class StrictJsonSyntax
        {
            private readonly string _text;
            private int _at;
            private int _values;
            internal StrictJsonSyntax(string text) { _text = text; }
            private char Peek => _at < _text.Length ? _text[_at] : '\0';
            private void Space()
            {
                while (_at < _text.Length && (Peek == ' ' || Peek == '\t' || Peek == '\r' || Peek == '\n')) _at++;
            }
            private bool Eat(char ch)
            {
                Space();
                if (_at >= _text.Length || Peek != ch) return false;
                _at++;
                return true;
            }
            internal bool IsObject()
            {
                Space();
                if (Peek != '{' || !Value(0)) return false;
                Space();
                return _at == _text.Length;
            }
            internal bool IsArray()
            {
                Space();
                if (Peek != '[' || !Value(0)) return false;
                Space();
                return _at == _text.Length;
            }

            private bool Value(int depth)
            {
                Space();
                if (depth > 8 || _at >= _text.Length || ++_values > MaxNodes) return false;
                if (Peek == '{')
                {
                    _at++;
                    if (Eat('}')) return true;
                    do
                    {
                        Space();
                        if (!String() || !Eat(':') || !Value(depth + 1)) return false;
                        if (Eat('}')) return true;
                    } while (Eat(','));
                    return false;
                }
                if (Peek == '[')
                {
                    _at++;
                    if (Eat(']')) return true;
                    do
                    {
                        if (!Value(depth + 1)) return false;
                        if (Eat(']')) return true;
                    } while (Eat(','));
                    return false;
                }
                if (Peek == '"') return String();
                if (Peek == 't') return Literal("true");
                if (Peek == 'f') return Literal("false");
                if (Peek == 'n') return Literal("null");
                return Integer();
            }
            private bool Literal(string value)
            {
                if (_text.Length - _at < value.Length ||
                    string.CompareOrdinal(_text, _at, value, 0, value.Length) != 0) return false;
                _at += value.Length;
                return true;
            }
            private bool Integer()
            {
                int begin = _at;
                if (Peek == '-') _at++;
                if (Peek == '0') { _at++; return true; }
                if (Peek < '1' || Peek > '9') return false;
                do { _at++; } while (Peek >= '0' && Peek <= '9');
                return _at - begin <= 20;
            }
            private bool String()
            {
                if (_at >= _text.Length || Peek != '"') return false;
                _at++;
                while (_at < _text.Length)
                {
                    char c = _text[_at++];
                    if (c == '"') return true;
                    if (c < ' ') return false;
                    if (c != '\\')
                    {
                        if (char.IsHighSurrogate(c))
                        {
                            if (_at >= _text.Length || !char.IsLowSurrogate(_text[_at++])) return false;
                        }
                        else if (char.IsLowSurrogate(c)) return false;
                        continue;
                    }
                    if (_at >= _text.Length) return false;
                    c = _text[_at++];
                    if (c == 'u')
                    {
                        if (!HexChar(out char u)) return false;
                        if (char.IsHighSurrogate(u))
                        {
                            if (_at + 2 > _text.Length || _text[_at++] != '\\' || _text[_at++] != 'u' ||
                                !HexChar(out char low) || !char.IsLowSurrogate(low)) return false;
                        }
                        else if (char.IsLowSurrogate(u)) return false;
                    }
                    else if ("\"\\/bfnrt".IndexOf(c) < 0) return false;
                }
                return false;
            }
            private bool HexChar(out char result)
            {
                result = (char)0;
                if (_at + 4 > _text.Length) return false;
                for (int i = 0; i < 4; i++)
                {
                    char c = _text[_at++];
                    if (!Uri.IsHexDigit(c)) return false;
                    result = (char)(result * 16 + Uri.FromHex(c));
                }
                return true;
            }
        }

        private static bool ValidTree(JToken token, ref int nodes)
        {
            if (++nodes > MaxNodes) return false;
            if (token is JObject obj)
            {
                if (obj.Count > MaxItems) return false;
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in obj.Properties())
                    if (prop.Name.Length > MaxId || ForbiddenKeys.Contains(prop.Name) ||
                        !names.Add(prop.Name) || !ValidTree(prop.Value, ref nodes))
                        return false;
                return true;
            }
            if (token is JArray array)
            {
                if (array.Count > MaxItems) return false;
                foreach (var item in array)
                    if (!ValidTree(item, ref nodes)) return false;
                return true;
            }
            // Null is required for an optional Drive template ID/rubric; schema checks reject it elsewhere.
            return token.Type == JTokenType.Null || token.Type == JTokenType.Boolean || token.Type == JTokenType.Integer ||
                (token.Type == JTokenType.String && ((string)token).Length <= MaxString);
        }

        private static JToken Field(JObject obj, string name) => obj.GetValue(name, StringComparison.OrdinalIgnoreCase);
        private static bool StringValue(JToken value, int maximum = MaxString) =>
            value?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)value) && ((string)value).Length <= maximum;
        internal static bool SafeId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= MaxId &&
            !ForbiddenKeys.Contains(id.Trim()) && !id.Any(char.IsControl);
        private static bool IdValue(JToken value) => value?.Type == JTokenType.String && SafeId((string)value);
        private static bool DistinctIds(JArray array, StringComparer comparer, int min, int max) =>
            array != null && array.Count >= min && array.Count <= max && array.All(IdValue) &&
            new HashSet<string>(array.Select(x => ((string)x).Trim()), comparer).Count == array.Count;
        private static bool Map(JToken token, Func<JToken, bool> validValue, bool requireValues)
        {
            if (!(token is JObject map) || (requireValues && map.Count == 0)) return false;
            return map.Properties().All(p => SafeId(p.Name) && p.Name == p.Name.Trim() && validValue(p.Value));
        }

        /// <summary>A blank object is a deliberate empty draft. A null document is not a write.</summary>
        internal static bool TryReadStudentAnswer(string json, out QuestionType? type) =>
            TryReadAnswer(json, isKey: false, out type, out _);

        internal enum StoredAnswerKind { Empty, Canonical, CompatibleLegacy, Ambiguous }

        private static string AnswerField(QuestionType type)
        {
            switch (type)
            {
                case QuestionType.SingleChoice: return "selectedId";
                case QuestionType.MultipleChoice: return "selectedIds";
                case QuestionType.TrueFalseCluster: return "answers";
                case QuestionType.FillInBlankDragDrop: return "filledBlanks";
                case QuestionType.Matching: return "pairs";
                case QuestionType.Ordering: return "order";
                case QuestionType.CloudPractice: return "practice";
                default: return null;
            }
        }

        private static readonly HashSet<string> AnswerFields = new HashSet<string>(
            new[] { "selectedId", "selectedIds", "answers", "filledBlanks", "pairs", "order", "practice" },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Read-only compatibility for old Doing attempts. The previous Json.NET grader ignored unknown
        /// fields and tolerated nonstandard quote syntax. Preserve that unambiguous value in memory;
        /// never rewrite StudentAnswerJson/revision. Duplicate, competing schemas, coercions and malformed
        /// nonempty historical data require explicit teacher adjudication, not a fabricated zero grade.
        /// </summary>
        internal static StoredAnswerKind ReadStoredAnswer(string raw, QuestionType type, out string canonical)
        {
            canonical = null;
            if (raw != null && raw.Length > MaxAnswerLength)
                return type == QuestionType.CloudPractice ? StoredAnswerKind.Canonical : StoredAnswerKind.Ambiguous;
            if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "null", StringComparison.Ordinal))
                return StoredAnswerKind.Empty;
            if (type == QuestionType.CloudPractice)
            {
                // Grading is manual and artifact-based. Display only a supported marker.
                if (TryReadAnswer(raw, isKey: false, out var marker, out var practice) && marker == type)
                    canonical = new JObject { ["practice"] = practice.Properties().Single().Value.DeepClone() }.ToString(Formatting.None);
                return StoredAnswerKind.Canonical;
            }
            if (TryReadAnswer(raw, isKey: false, out var actual, out var strict))
            {
                if (!actual.HasValue) return StoredAnswerKind.Empty;
                if (actual.Value != type) return StoredAnswerKind.Ambiguous;
                var prop = strict.Properties().Single();
                string expected = AnswerField(type);
                if (string.Equals(prop.Name, expected, StringComparison.Ordinal))
                {
                    canonical = raw;
                    return StoredAnswerKind.Canonical;
                }
                canonical = new JObject { [expected] = prop.Value.DeepClone() }.ToString(Formatting.None);
                return StoredAnswerKind.CompatibleLegacy;
            }
            string field = AnswerField(type);
            if (field == null || !TryReadBoundedObject(raw, MaxAnswerLength, strict: false, out var old))
                return StoredAnswerKind.Ambiguous;
            if (old.Count == 0) return StoredAnswerKind.Empty;
            var fields = old.Properties().Where(p => AnswerFields.Contains(p.Name)).ToList();
            if (fields.Count != 1 || !string.Equals(fields[0].Name, field, StringComparison.OrdinalIgnoreCase))
                return StoredAnswerKind.Ambiguous;
            // The old typed deserializer ignored extra unknown fields. No coercion, competing
            // answer property, duplicate property or unsafe type/prototype metadata is accepted.
            var normal = new JObject { [field] = fields[0].Value.DeepClone() }.ToString(Formatting.None);
            if (normal.IndexOf('\uFFFD') >= 0 || !ValidStudentAnswerFor(normal, type))
                return StoredAnswerKind.Ambiguous;
            canonical = normal;
            return StoredAnswerKind.CompatibleLegacy;
        }

        internal static bool ValidStudentAnswerFor(string json, QuestionType type) =>
            TryReadStudentAnswer(json, out var actual) && (!actual.HasValue || actual.Value == type);

        internal static bool ValidKey(string json, QuestionType type) =>
            TryReadAnswer(json, isKey: true, out var actual, out _) && actual == type;

        private static bool TryReadAnswer(string json, bool isKey, out QuestionType? type, out JObject obj)
        {
            type = null;
            if (!TryReadObject(json, MaxAnswerLength, out obj)) return false;
            if (obj.Count == 0) return !isKey;
            if (obj.Count != 1) return false;
            var prop = obj.Properties().Single();
            var value = prop.Value;
            switch (prop.Name.ToLowerInvariant())
            {
                case "selectedid":
                    if (!IdValue(value)) return false;
                    type = QuestionType.SingleChoice;
                    break;
                case "selectedids":
                    if (!DistinctIds(value as JArray, StringComparer.OrdinalIgnoreCase, isKey ? 2 : 0, 6)) return false;
                    type = QuestionType.MultipleChoice;
                    break;
                case "answers":
                    if (!Map(value, t => t.Type == JTokenType.Boolean, isKey)) return false;
                    type = QuestionType.TrueFalseCluster;
                    break;
                case "filledblanks":
                    if (!Map(value, t => StringValue(t), isKey)) return false;
                    type = QuestionType.FillInBlankDragDrop;
                    break;
                case "pairs":
                    if (!Map(value, IdValue, isKey)) return false;
                    type = QuestionType.Matching;
                    break;
                case "order":
                    if (!DistinctIds(value as JArray, StringComparer.Ordinal, isKey ? 3 : 0, 8)) return false;
                    type = QuestionType.Ordering;
                    break;
                case "practice":
                    if (isKey || value.Type != JTokenType.String ||
                        ((string)value != "opened" && (string)value != "uploaded")) return false;
                    type = QuestionType.CloudPractice;
                    break;
                default:
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Student display is a closed projection, never a serialization of the stored options JObject.
        /// Older authoring/imports could leave extra answer flags or teacher metadata in options.
        /// Keep the exact IDs and text the learner sees; discard every other property, including
        /// nested props and practice template identifiers. The stored options and key remain unchanged
        /// for snapshot grading and the separately authorized teacher editor.
        /// </summary>
        internal static JObject ProjectDisplayOptions(QuestionType type, string optionsJson)
        {
            if (!TryReadObject(optionsJson, MaxOptionsLength, out var options)) return new JObject();
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice:
                    var choices = DisplayItems(Field(options, "options"), "text",
                        StringComparer.OrdinalIgnoreCase, normalizeIds: true);
                    return choices == null ? new JObject() : new JObject { ["options"] = choices };
                case QuestionType.TrueFalseCluster:
                    var statements = DisplayItems(Field(options, "statements"), "content",
                        StringComparer.Ordinal, legacyStatementText: true);
                    return statements == null ? new JObject() : new JObject { ["statements"] = statements };
                case QuestionType.FillInBlankDragDrop:
                    var blanks = Field(options, "blankKeys") as JArray;
                    var bank = Field(options, "wordBank") as JArray;
                    if (!DistinctIds(blanks, StringComparer.Ordinal, 1, MaxItems) || bank == null ||
                        bank.Count == 0 || !bank.All(x => StringValue(x))) return new JObject();
                    return new JObject { ["blankKeys"] = blanks.DeepClone(), ["wordBank"] = bank.DeepClone() };
                case QuestionType.Matching:
                    var left = DisplayItems(Field(options, "leftColumn"), "content", StringComparer.Ordinal);
                    var right = DisplayItems(Field(options, "rightColumn"), "content", StringComparer.OrdinalIgnoreCase, normalizeIds: true);
                    return left == null || right == null ? new JObject() : new JObject { ["leftColumn"] = left, ["rightColumn"] = right };
                case QuestionType.Ordering:
                    var steps = DisplayItems(Field(options, "items"), "content", StringComparer.Ordinal);
                    return steps == null ? new JObject() : new JObject { ["items"] = steps };
                case QuestionType.CloudPractice:
                    var appType = Field(options, "appType");
                    if (appType?.Type != JTokenType.Integer ||
                        !int.TryParse(appType.ToString(Formatting.None), NumberStyles.Integer, CultureInfo.InvariantCulture, out int app) ||
                        !Enum.IsDefined(typeof(WorkspaceAppType), app))
                        return new JObject();
                    return new JObject { ["appType"] = app };
                default:
                    return new JObject();
            }
        }

        private static JArray DisplayItems(JToken token, string textField, StringComparer comparer,
            bool legacyStatementText = false, bool normalizeIds = false)
        {
            if (!ReadOptionItems(token, textField, comparer, out _, legacyStatementText, normalizeIds))
                return null;
            var safe = new JArray();
            foreach (var entry in (JArray)token)
            {
                var item = (JObject)entry;
                // True/False historically used "text" in some authoring imports. Canonicalize
                // the public prop before shuffle so legitimate old statement content survives.
                var text = Field(item, textField) ?? (legacyStatementText ? Field(item, "text") : null);
                safe.Add(new JObject { ["id"] = (string)Field(item, "id"), [textField] = (string)text });
            }
            return safe;
        }

        internal static string SerializeDisplayOptions(JObject projected) =>
            JsonConvert.SerializeObject(projected, new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeHtml });

        internal static string ProjectDisplayOptionsJson(QuestionType type, string optionsJson) =>
            SerializeDisplayOptions(ProjectDisplayOptions(type, optionsJson));

        private static bool ExactFields(JObject obj, params string[] names) =>
            obj.Properties().All(p => names.Contains(p.Name, StringComparer.OrdinalIgnoreCase));

        private static bool ReadOptionItems(JToken token, string textField, StringComparer comparer, out HashSet<string> ids,
            bool legacyStatementText = false, bool normalizeIds = false)
        {
            ids = new HashSet<string>(comparer);
            if (!(token is JArray array) || array.Count == 0) return false;
            foreach (var entry in array)
            {
                if (!(entry is JObject item) || !IdValue(Field(item, "id")) ||
                    !StringValue(Field(item, textField) ?? (legacyStatementText ? Field(item, "text") : null)) ||
                    !ids.Add(normalizeIds ? ((string)Field(item, "id")).Trim() : (string)Field(item, "id")))
                    return false;
                // New teacher input checks its schema below. Legacy read permits historical extra fields,
                // while all rendered JSON is still parsed and escaped, never emitted as raw input.
            }
            return true;
        }

        /// <summary>
        /// Validate identities and types for both historical grading and writes. Historical option counts
        /// may differ from current authoring rules; no automatic regrade or retroactive option-count rule.
        /// </summary>
        internal static bool KeyMatchesOptions(QuestionType type, string optionsJson, string keyJson)
        {
            if (type == QuestionType.CloudPractice) return true; // practice is always manually graded
            if (!ValidKey(keyJson, type) || !TryReadObject(keyJson, MaxAnswerLength, out var key) ||
                !TryReadObject(optionsJson, MaxOptionsLength, out var options))
                return false;
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice:
                    if (!ReadOptionItems(Field(options, "options"), "text", StringComparer.OrdinalIgnoreCase, out var choices, normalizeIds: true)) return false;
                    return type == QuestionType.SingleChoice
                        ? choices.Contains(((string)Field(key, "selectedId")).Trim())
                        : ((JArray)Field(key, "selectedIds")).All(x => choices.Contains(((string)x).Trim()));
                case QuestionType.TrueFalseCluster:
                    return ReadOptionItems(Field(options, "statements"), "content", StringComparer.Ordinal, out var statements, true) &&
                        statements.SetEquals(((JObject)Field(key, "answers")).Properties().Select(p => p.Name));
                case QuestionType.FillInBlankDragDrop:
                    var blanks = Field(options, "blankKeys") as JArray;
                    var bank = Field(options, "wordBank") as JArray;
                    if (!DistinctIds(blanks, StringComparer.Ordinal, 1, MaxItems) || bank == null || bank.Count == 0 ||
                        !bank.All(x => StringValue(x))) return false;
                    var fillMap = (JObject)Field(key, "filledBlanks");
                    var words = new HashSet<string>(bank.Select(x => ((string)x).Trim()), StringComparer.OrdinalIgnoreCase);
                    return new HashSet<string>(blanks.Select(x => (string)x), StringComparer.Ordinal).SetEquals(fillMap.Properties().Select(p => p.Name)) &&
                        fillMap.Properties().All(p => words.Contains(((string)p.Value).Trim()));
                case QuestionType.Matching:
                    if (!ReadOptionItems(Field(options, "leftColumn"), "content", StringComparer.Ordinal, out var left) ||
                        !ReadOptionItems(Field(options, "rightColumn"), "content", StringComparer.OrdinalIgnoreCase, out var right, normalizeIds: true)) return false;
                    var pairs = (JObject)Field(key, "pairs");
                    return left.SetEquals(pairs.Properties().Select(p => p.Name)) &&
                        pairs.Properties().All(p => right.Contains(((string)p.Value).Trim()));
                case QuestionType.Ordering:
                    return ReadOptionItems(Field(options, "items"), "content", StringComparer.Ordinal, out var steps) &&
                        steps.SetEquals(((JArray)Field(key, "order")).Select(x => (string)x)) &&
                        ((JArray)Field(options, "items")).Select(x => (string)Field((JObject)x, "id"))
                            .SequenceEqual(((JArray)Field(key, "order")).Select(x => (string)x), StringComparer.Ordinal);
                default:
                    return false;
            }
        }

        internal static bool ValidAuthoringOptions(QuestionType type, string optionsJson)
        {
            if (!TryReadObject(optionsJson, MaxOptionsLength, out var options)) return false;
            switch (type)
            {
                case QuestionType.SingleChoice:
                case QuestionType.MultipleChoice:
                    return ExactFields(options, "options") && ValidNewItems(Field(options, "options"), "text");
                case QuestionType.TrueFalseCluster:
                    return ExactFields(options, "statements") && ValidNewItems(Field(options, "statements"), "content");
                case QuestionType.FillInBlankDragDrop:
                    return ExactFields(options, "blankKeys", "wordBank");
                case QuestionType.Matching:
                    return ExactFields(options, "leftColumn", "rightColumn") && ValidNewItems(Field(options, "leftColumn"), "content") &&
                        ValidNewItems(Field(options, "rightColumn"), "content");
                case QuestionType.Ordering:
                    return ExactFields(options, "items") && ValidNewItems(Field(options, "items"), "content");
                case QuestionType.CloudPractice:
                    return ExactFields(options, "appType", "templateFileId") && Field(options, "appType")?.Type == JTokenType.Integer &&
                        (Field(options, "templateFileId") == null || Field(options, "templateFileId").Type == JTokenType.Null ||
                            Field(options, "templateFileId").Type == JTokenType.String);
                default:
                    return false;
            }
        }

        private static bool ValidNewItems(JToken token, string textField) =>
            token is JArray array && array.All(item => item is JObject obj &&
                ExactFields(obj, "id", textField) && IdValue(Field(obj, "id")) &&
                (string)Field(obj, "id") == ((string)Field(obj, "id")).Trim() && StringValue(Field(obj, textField)));

        internal static bool ValidPracticeKey(string json)
        {
            return TryReadObject(json, MaxAnswerLength, out var key) && ExactFields(key, "rubric") &&
                (Field(key, "rubric") == null || Field(key, "rubric").Type == JTokenType.Null ||
                Field(key, "rubric").Type == JTokenType.String);
        }
    }
}
