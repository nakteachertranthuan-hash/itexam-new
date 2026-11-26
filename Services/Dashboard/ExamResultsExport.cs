using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;
using itexam_v2.Models.Dashboard;

namespace itexam_v2.Services.Dashboard
{
    public class ExamAnswerScore
    {
        public decimal EarnedScore { get; set; }
        public bool RequiresManualGrading { get; set; }
        public bool IsGraded { get; set; }
        public string TeacherFeedback { get; set; }
    }

    public class ExamResultExportRow
    {
        public string Username { get; set; }
        public string FullName { get; set; }
        public string StatusText { get; set; }
        public int? AttemptNumber { get; set; }
        public string SubmitTimeText { get; set; }
        public decimal? ObjectiveScore { get; set; }
        public decimal? PracticeScore { get; set; }
        public bool HasPractice { get; set; }
        public bool PracticePending { get; set; }
        public decimal? TotalScore { get; set; }
        public string Feedback { get; set; }
    }

    public class ExamResultExportSheet
    {
        public string ClassName { get; set; }
        public List<ExamResultExportRow> Rows { get; set; } = new List<ExamResultExportRow>();
    }

    public class ExamResultsExportFile
    {
        public byte[] Content { get; set; }
        public string FileName { get; set; }
    }

    /// <summary>
    /// Tệp Excel kết quả một đề kiểm tra: mỗi lớp một sheet, tách điểm trắc nghiệm và điểm thực hành.
    /// </summary>
    public static class ExamResultsWorkbook
    {
        public const string PendingText = "Chờ chấm";
        public const string ProvisionalSuffix = " (tạm tính)";
        private static readonly char[] InvalidSheetChars = { '[', ']', ':', '*', '?', '/', '\\' };

        public static readonly string[] Headers =
        {
            "STT", "Tên đăng nhập", "Họ và tên", "Trạng thái", "Lần làm", "Giờ nộp",
            "Điểm trắc nghiệm", "Điểm thực hành", "Tổng điểm", "Nhận xét của giáo viên"
        };

        public static ExamResultExportRow ToRow(ClassExamStudentStatusItem item, IEnumerable<ExamAnswerScore> answers)
        {
            var row = new ExamResultExportRow
            {
                Username = item.Username,
                FullName = item.StudentName,
                SubmitTimeText = item.SubmitTimeText
            };

            if (item.StatusCode != "Completed")
            {
                row.StatusText = item.StatusCode == "Doing" ? "Đang làm" : "Chưa làm";
                return row;
            }

            var list = (answers ?? Enumerable.Empty<ExamAnswerScore>()).ToList();
            var practice = list.Where(a => a.RequiresManualGrading).ToList();
            row.AttemptNumber = item.AttemptNumber;
            row.ObjectiveScore = Math.Round(list.Where(a => !a.RequiresManualGrading).Sum(a => a.EarnedScore), 2);
            row.HasPractice = practice.Count > 0;
            row.PracticePending = practice.Any(a => !a.IsGraded);
            row.PracticeScore = row.HasPractice && !row.PracticePending ? Math.Round(practice.Sum(a => a.EarnedScore), 2) : (decimal?)null;
            row.TotalScore = item.TotalScore;
            row.Feedback = string.Join("; ", practice.Select(a => a.TeacherFeedback).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()));
            row.StatusText = (row.PracticePending ? "Đã nộp – chờ chấm thực hành" : "Đã nộp") +
                (item.IsCurrentlyRetaking ? " (đang làm lại)" : "");
            return row;
        }

        public static string SheetName(string className, ISet<string> used)
        {
            string name = new string((className ?? string.Empty).Where(c => Array.IndexOf(InvalidSheetChars, c) < 0).ToArray()).Trim().Trim('\'');
            if (name.Length == 0) name = "Lop";
            if (name.Length > 31) name = name.Substring(0, 31);
            string candidate = name;
            for (int i = 2; used.Contains(candidate); i++)
            {
                string suffix = " (" + i + ")";
                candidate = (name.Length + suffix.Length > 31 ? name.Substring(0, 31 - suffix.Length) : name) + suffix;
            }
            used.Add(candidate);
            return candidate;
        }

        public static string FileName(string examTitle, DateTime now)
        {
            string normalized = (examTitle ?? string.Empty).Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (char c in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(c < 128 && char.IsLetterOrDigit(c) ? c : '_');
            }
            string slug = string.Join("_", sb.ToString().Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries));
            if (slug.Length > 60) slug = slug.Substring(0, 60);
            return "Ket_qua_" + (slug.Length > 0 ? slug + "_" : "") + now.ToString("yyyyMMdd") + ".xlsx";
        }

        public static byte[] Build(string examTitle, IEnumerable<ExamResultExportSheet> sheets)
        {
            using (var wb = new XLWorkbook())
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var list = (sheets ?? Enumerable.Empty<ExamResultExportSheet>()).ToList();
                if (list.Count == 0)
                {
                    var empty = wb.Worksheets.Add("KetQua");
                    empty.Cell(1, 1).SetValue("Không có lớp nào được phân công cho đề kiểm tra này.");
                }

                foreach (var sheet in list)
                {
                    var ws = wb.Worksheets.Add(SheetName(sheet.ClassName, used));
                    SetText(ws.Cell(1, 1), "Kết quả: " + examTitle + " – Lớp " + sheet.ClassName);
                    ws.Cell(1, 1).Style.Font.Bold = true;
                    for (int c = 0; c < Headers.Length; c++) ws.Cell(3, c + 1).SetValue(Headers[c]);
                    ws.Row(3).Style.Font.Bold = true;

                    int r = 4;
                    foreach (var row in sheet.Rows)
                    {
                        ws.Cell(r, 1).SetValue(r - 3);
                        SetText(ws.Cell(r, 2), row.Username);
                        SetText(ws.Cell(r, 3), row.FullName);
                        SetText(ws.Cell(r, 4), row.StatusText);
                        if (row.AttemptNumber.HasValue) ws.Cell(r, 5).SetValue(row.AttemptNumber.Value);
                        SetText(ws.Cell(r, 6), row.SubmitTimeText);
                        if (row.ObjectiveScore.HasValue) ws.Cell(r, 7).SetValue(row.ObjectiveScore.Value);
                        if (row.PracticeScore.HasValue) ws.Cell(r, 8).SetValue(row.PracticeScore.Value);
                        else if (row.ObjectiveScore.HasValue) SetText(ws.Cell(r, 8), row.PracticePending ? PendingText : "-");
                        if (row.TotalScore.HasValue && row.PracticePending)
                            SetText(ws.Cell(r, 9), row.TotalScore.Value.ToString("0.##", CultureInfo.InvariantCulture) + ProvisionalSuffix);
                        else if (row.TotalScore.HasValue)
                            ws.Cell(r, 9).SetValue(row.TotalScore.Value);
                        SetText(ws.Cell(r, 10), row.Feedback);
                        r++;
                    }
                    ws.Columns(1, Headers.Length).AdjustToContents();
                }

                using (var ms = new MemoryStream())
                {
                    wb.SaveAs(ms);
                    return ms.ToArray();
                }
            }
        }

        private static void SetText(IXLCell cell, string value)
        {
            cell.Style.NumberFormat.Format = "@";
            cell.SetValue(value ?? string.Empty);
            cell.DataType = XLDataType.Text;
        }
    }
}
