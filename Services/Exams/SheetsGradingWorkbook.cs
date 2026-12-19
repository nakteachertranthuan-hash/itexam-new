using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
        private const int MaxTabs = 30;
        private const int MaxChangeChars = 24000;
        private const int MaxRawContextChars = 8000;
        private const int MaxRubricChars = 8000;
        private readonly Dictionary<string, Sheet> _sheets = new Dictionary<string, Sheet>(StringComparer.Ordinal);

        internal static SheetsGradingWorkbook Read(Stream input, bool template)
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
                    foreach (var sheet in workbook.Worksheets)
                    {
                        if (result._sheets.Count >= MaxTabs)
                            throw TooLarge();
                        if (!template && sheet.Name == RequirementsTab)
                            continue;

                        var captured = new Sheet { Charts = charts[sheet.Name] };
                        result._sheets.Add(sheet.Name, captured);
                        foreach (var cell in sheet.CellsUsed(XLCellsUsedOptions.AllFormats | XLCellsUsedOptions.Contents))
                        {
                            if (++cellCount > MaxCells)
                                throw TooLarge();
                            string value = Convert.ToString(cell.HasFormula ? cell.CachedValue : cell.Value,
                                CultureInfo.InvariantCulture) ?? string.Empty;
                            string formula = cell.HasFormula ? cell.FormulaA1 : null;
                            var style = cell.Style;
                            captured.Cells.Add(cell.Address.ToString(), new Cell
                            {
                                Value = value,
                                DataType = cell.DataType.ToString(),
                                Formula = formula,
                                Format = template && sheet.Name == RequirementsTab ? null : JsonConvert.SerializeObject(new
                                {
                                    number = style.NumberFormat.Format,
                                    numberId = style.NumberFormat.NumberFormatId,
                                    bold = style.Font.Bold,
                                    italic = style.Font.Italic,
                                    font = style.Font.FontColor.ToString(),
                                    fill = style.Fill.BackgroundColor.ToString(),
                                    alignment = style.Alignment.Horizontal.ToString()
                                })
                            });
                        }
                    }
                }
                if (template)
                {
                    if (result.Requirements.Length == 0)
                        throw new InvalidDataException("Tệp đề phải có sheet YEU_CAU ghi yêu cầu và số điểm từng ý.");
                    if (result._sheets.Count <= 1)
                        throw new InvalidDataException("Tệp đề phải có ít nhất một sheet dữ liệu thô ngoài YEU_CAU.");
                    if (result.Requirements.Length > MaxRubricChars)
                        throw new InvalidDataException("Nội dung sheet YEU_CAU quá dài để chấm tự động.");
                }
                return result;
            }
            catch (Exception ex) when (!(ex is InvalidDataException) && !(ex is OperationCanceledException) &&
                !(ex is OutOfMemoryException))
            {
                throw new InvalidDataException("Không đọc được tệp Excel hợp lệ.", ex);
            }
        }

        internal string Requirements => _sheets.TryGetValue(RequirementsTab, out var sheet)
            ? string.Join("\n", sheet.Cells.Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Value))
                .Select(pair => pair.Key + ": " + pair.Value.Value))
            : string.Empty;

        internal string DifferenceFrom(SheetsGradingWorkbook template)
        {
            var evidence = new JArray();
            var rawContext = new List<(JObject Tab, List<KeyValuePair<string, Cell>> Cells)>();
            int changeChars = 0;
            foreach (string name in template._sheets.Keys.Union(_sheets.Keys).Where(name => name != RequirementsTab))
            {
                template._sheets.TryGetValue(name, out var before);
                _sheets.TryGetValue(name, out var after);
                var cells = new List<object>();
                var unchangedInputs = new List<KeyValuePair<string, Cell>>();
                foreach (string address in (before?.Cells.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
                    .Union(after?.Cells.Keys.AsEnumerable() ?? Enumerable.Empty<string>()))
                {
                    Cell old = null, current = null;
                    before?.Cells.TryGetValue(address, out old);
                    after?.Cells.TryGetValue(address, out current);
                    if (old?.Value == current?.Value && old?.DataType == current?.DataType &&
                        old?.Formula == current?.Formula && old?.Format == current?.Format)
                    {
                        if (old != null && (!string.IsNullOrEmpty(old.Value) || old.Formula != null))
                            unchangedInputs.Add(new KeyValuePair<string, Cell>(address, old));
                        continue;
                    }
                    changeChars += JsonConvert.SerializeObject(new
                    {
                        address,
                        before = old?.ChangeContent(),
                        after = current?.ChangeContent()
                    }).Length + 1;
                    if (changeChars > MaxChangeChars)
                        throw TooLarge();
                    cells.Add(new { address, before = old, after = current });
                }
                var tab = JObject.FromObject(new { sheet = name, beforeCharts = before?.Charts, afterCharts = after?.Charts,
                    cells, raw = Array.Empty<object>(), rawTruncated = false });
                evidence.Add(tab);
                rawContext.Add((tab, unchangedInputs));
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
            new InvalidDataException("Tệp Excel hoặc số ô thay đổi vượt giới hạn chấm tự động; hãy chấm thủ công.");

        private sealed class Sheet
        {
            public readonly Dictionary<string, Cell> Cells = new Dictionary<string, Cell>(StringComparer.Ordinal);
            public int Charts { get; set; }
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
