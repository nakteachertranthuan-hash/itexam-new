using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Exams
{
    internal sealed class SheetsGradingWorkbook
    {
        internal const string MimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        internal const string RequirementsTab = "YEU_CAU";
        internal const int MaxBytes = 20 * 1024 * 1024;
        private const int MaxCells = 25000;
        private const int MaxBlankFormatsPerSheet = 128;
        private const int MaxTabs = 30;
        private const int MaxChangeChars = 24000;
        private const int MaxRawContextChars = 8000;
        private const int MaxRubricChars = 8000;
        private readonly Dictionary<string, Sheet> _sheets = new Dictionary<string, Sheet>(StringComparer.OrdinalIgnoreCase);
        private string _firstSheet;
        internal string Requirements { get; private set; }
        internal string FileHash { get; private set; }

        internal static SheetsGradingWorkbook ReadGradingFile(Stream input) => Read(input, gradingFile: true);

        internal static SheetsGradingWorkbook ReadSubmission(Stream input) => Read(input, gradingFile: false);

        private static SheetsGradingWorkbook Read(Stream input, bool gradingFile)
        {
            if (input == null || !input.CanSeek || input.Length == 0 || input.Length > MaxBytes)
                throw new InvalidDataException("Tệp Excel trống hoặc vượt quá 20 MB.");
            try
            {
                var result = new SheetsGradingWorkbook();
                input.Position = 0;
                using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
                {
                    if (zip.Entries.Count > 512 || zip.Entries.Sum(entry => entry.Length) > 48L * 1024 * 1024)
                        throw TooLarge();
                }

                input.Position = 0;
                Dictionary<string, int> charts;
                using (var document = SpreadsheetDocument.Open(input, false))
                {
                    if (gradingFile && document.DocumentType != DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook)
                        throw new InvalidDataException("Tệp chấm điểm phải là tệp Excel .xlsx.");
                    var book = document.WorkbookPart;
                    charts = book.Workbook.Sheets.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>()
                        .ToDictionary(s => s.Name.Value,
                            s => (book.GetPartById(s.Id.Value) as WorksheetPart)?.DrawingsPart?.ChartParts.Count() ?? 0,
                            StringComparer.Ordinal);
                }

                input.Position = 0;
                int cellCount = 0;
                using (var workbook = new XLWorkbook(input))
                {
                    if (workbook.Worksheets.Count > MaxTabs)
                        throw TooLarge();
                    IXLWorksheet rubric = null;
                    if (gradingFile)
                    {
                        if (workbook.Worksheets.Count != 2)
                            throw new InvalidDataException("Tệp chấm điểm phải có đúng hai sheet: bảng dữ liệu và yêu cầu chấm theo từng phần.");
                        rubric = workbook.Worksheets.FirstOrDefault(sheet =>
                            string.Equals(sheet.Name, RequirementsTab, StringComparison.OrdinalIgnoreCase))
                            ?? workbook.Worksheet(2);
                        result.Requirements = ReadRequirements(rubric);
                    }
                    foreach (var sheet in workbook.Worksheets)
                    {
                        if (gradingFile ? sheet.Name == rubric.Name :
                            string.Equals(sheet.Name, RequirementsTab, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var captured = new Sheet { Charts = charts[sheet.Name] };
                        result._sheets.Add(sheet.Name, captured);
                        if (result._firstSheet == null)
                            result._firstSheet = sheet.Name;
                        foreach (var cell in sheet.CellsUsed(XLCellsUsedOptions.Contents))
                        {
                            if (++cellCount > MaxCells)
                                throw TooLarge();
                            captured.Cells.Add(cell.Address.ToString(), CaptureCell(cell));
                        }
                        int blankFormats = 0;
                        foreach (var cell in sheet.CellsUsed(XLCellsUsedOptions.NormalFormats))
                        {
                            string address = cell.Address.ToString();
                            if (captured.Cells.ContainsKey(address))
                                continue;
                            if (blankFormats++ == MaxBlankFormatsPerSheet)
                            {
                                captured.BlankFormatsTruncated = true;
                                break;
                            }
                            captured.Cells.Add(address, CaptureCell(cell));
                        }
                    }
                }
                if (gradingFile && !result._sheets[result._firstSheet].Cells.Values.Any(cell =>
                    !string.IsNullOrWhiteSpace(cell.Value) || cell.Formula != null))
                    throw new InvalidDataException("Sheet bảng dữ liệu trong tệp chấm điểm không được để trống.");
                if (gradingFile)
                {
                    input.Position = 0;
                    using (var hash = SHA256.Create())
                        result.FileHash = Convert.ToBase64String(hash.ComputeHash(input));
                }
                return result;
            }
            catch (Exception ex) when (!(ex is InvalidDataException) && !(ex is OperationCanceledException) &&
                !(ex is OutOfMemoryException))
            {
                throw new InvalidDataException("Không đọc được tệp Excel hợp lệ.", ex);
            }
        }

        private static string ReadRequirements(IXLWorksheet rubric)
        {
            var parts = new List<string>();
            decimal total = 0;
            int chars = 0;
            var rows = rubric.Columns(1, 2).CellsUsed()
                .Select(cell => cell.Address.RowNumber).Distinct().OrderBy(number => number);
            bool first = true;
            foreach (int row in rows)
            {
                var requirement = rubric.Cell(row, 1);
                var points = rubric.Cell(row, 2);
                string text = CellValue(requirement).Trim();
                string score = CellValue(points).Trim();
                if (text.Length == 0 && score.Length == 0)
                    continue;
                bool header = first && (string.Equals(score, "Điểm", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(score, "Số điểm", StringComparison.OrdinalIgnoreCase));
                first = false;
                if (header)
                    continue;
                if (text.Length == 0 || !decimal.TryParse(score.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out decimal value) || value <= 0 || value > decimal.MaxValue - total)
                    throw new InvalidDataException($"Sheet yêu cầu, dòng {row}: cột A phải ghi yêu cầu, cột B phải là số điểm lớn hơn 0.");
                total += value;
                string part = text + " (" + value.ToString(CultureInfo.InvariantCulture) + " điểm)";
                chars += part.Length + 1;
                if (chars > MaxRubricChars)
                    throw new InvalidDataException("Nội dung sheet yêu cầu quá dài để chấm tự động.");
                parts.Add(part);
            }
            if (parts.Count == 0)
                throw new InvalidDataException("Sheet yêu cầu phải có ít nhất một mục chấm với số điểm lớn hơn 0.");
            return string.Join("\n", parts) + "\nTổng điểm theo tệp: " + total.ToString(CultureInfo.InvariantCulture);
        }

        private static string CellValue(IXLCell cell) =>
            Convert.ToString(cell.HasFormula ? cell.CachedValue : cell.Value, CultureInfo.InvariantCulture) ?? string.Empty;

        private static Cell CaptureCell(IXLCell cell)
        {
            var style = cell.Style;
            return new Cell
            {
                Value = CellValue(cell),
                DataType = cell.DataType.ToString(),
                Formula = cell.HasFormula ? cell.FormulaA1 : null,
                Format = JsonConvert.SerializeObject(new
                {
                    number = style.NumberFormat.Format,
                    numberId = style.NumberFormat.NumberFormatId,
                    bold = style.Font.Bold,
                    italic = style.Font.Italic,
                    font = style.Font.FontColor.ToString(),
                    fill = style.Fill.BackgroundColor.ToString(),
                    alignment = style.Alignment.Horizontal.ToString()
                })
            };
        }

        internal string DifferenceFrom(SheetsGradingWorkbook baseline) => DifferenceFrom(baseline, out _);

        internal string DifferenceFrom(SheetsGradingWorkbook baseline, out bool changesTruncated)
        {
            var evidence = new JArray();
            var rawContext = new List<(JObject Tab, List<KeyValuePair<string, Cell>> Cells)>();
            var changes = new List<(JObject Tab, string Address, Cell Before, Cell After, bool FormatOnly)>();
            changesTruncated = false;
            string dataSheet = _sheets.Keys.FirstOrDefault(name =>
                StringComparer.OrdinalIgnoreCase.Equals(name, baseline._firstSheet)) ?? _firstSheet ?? baseline._firstSheet;
            foreach (string name in _sheets.Keys.Union(new[] { dataSheet }, StringComparer.OrdinalIgnoreCase))
            {
                var before = StringComparer.OrdinalIgnoreCase.Equals(name, dataSheet) ? baseline._sheets[baseline._firstSheet] : null;
                _sheets.TryGetValue(name, out var after);
                bool blankFormatsTruncated = before?.BlankFormatsTruncated == true || after?.BlankFormatsTruncated == true;
                changesTruncated |= blankFormatsTruncated;
                var tab = JObject.FromObject(new { sheet = name, beforeCharts = before?.Charts, afterCharts = after?.Charts,
                    cells = Array.Empty<object>(), raw = Array.Empty<object>(), rawTruncated = false, omittedChanges = 0,
                    blankFormatsTruncated });
                var unchangedInputs = new List<KeyValuePair<string, Cell>>();
                foreach (string address in (before?.Cells.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
                    .Union(after?.Cells.Keys.AsEnumerable() ?? Enumerable.Empty<string>()))
                {
                    Cell old = null, current = null;
                    before?.Cells.TryGetValue(address, out old);
                    after?.Cells.TryGetValue(address, out current);
                    bool sameContent = old?.Value == current?.Value && old?.DataType == current?.DataType &&
                        old?.Formula == current?.Formula;
                    bool blankOnly = string.IsNullOrEmpty(old?.Value) && old?.Formula == null &&
                        string.IsNullOrEmpty(current?.Value) && current?.Formula == null;
                    if (blankOnly && ((old == null && before?.BlankFormatsTruncated == true) ||
                        (current == null && after?.BlankFormatsTruncated == true)))
                        continue;
                    if (sameContent && old?.Format == current?.Format)
                    {
                        if (old != null && (!string.IsNullOrEmpty(old.Value) || old.Formula != null))
                            unchangedInputs.Add(new KeyValuePair<string, Cell>(address, old));
                        continue;
                    }
                    bool formatOnly = sameContent || blankOnly;
                    changes.Add((tab, address, old, current, formatOnly));
                }
                evidence.Add(tab);
                rawContext.Add((tab, unchangedInputs));
            }
            int remainingChanges = MaxChangeChars;
            foreach (var change in changes.OrderBy(c => c.FormatOnly))
            {
                int size = JsonConvert.SerializeObject(new
                {
                    address = change.Address,
                    before = change.Before?.ChangeContent(),
                    after = change.After?.ChangeContent()
                }).Length + 1;
                if (size > remainingChanges)
                {
                    change.Tab["omittedChanges"] = (int)change.Tab["omittedChanges"] + 1;
                    changesTruncated = true;
                    continue;
                }
                ((JArray)change.Tab["cells"]).Add(JObject.FromObject(new
                {
                    address = change.Address,
                    before = change.Before,
                    after = change.After
                }));
                remainingChanges -= size;
            }
            int remaining = MaxRawContextChars;
            foreach (var (tab, inputs) in rawContext)
            {
                var raw = (JArray)tab["raw"];
                foreach (var input in inputs)
                {
                    var entry = new JArray(input.Key, input.Value.Value, input.Value.DataType, input.Value.Formula);
                    int size = entry.ToString(Formatting.None).Length + (raw.Count > 0 ? 1 : 0);
                    if (size > remaining)
                    {
                        tab["rawTruncated"] = true;
                        continue;
                    }
                    raw.Add(entry);
                    remaining -= size;
                }
            }
            return evidence.ToString(Formatting.None);
        }

        private static InvalidDataException TooLarge() =>
            new InvalidDataException("Tệp Excel vượt giới hạn đọc an toàn (dung lượng giải nén, số sheet hoặc số ô); hãy chấm thủ công.");

        private sealed class Sheet
        {
            public readonly Dictionary<string, Cell> Cells = new Dictionary<string, Cell>(StringComparer.Ordinal);
            public int Charts { get; set; }
            public bool BlankFormatsTruncated { get; set; }
        }

        private sealed class Cell
        {
            public string Value { get; set; }
            public string DataType { get; set; }
            public string Formula { get; set; }
            public string Format { get; set; }

            internal object ChangeContent() => new { Value, Formula, Format };
        }
    }
}
