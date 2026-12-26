using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;

namespace itexam_v2.Services.Admin
{
    public class AdminImportRow
    {
        public int RowNumber { get; set; }
        public string RoleText { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public string ClassName { get; set; }
        public string SubjectCode { get; set; }
        public UserRole? Role { get; set; }
        public int? ClassId { get; set; }
        public int? SubjectId { get; set; }
        public List<string> Errors { get; } = new List<string>();
        public bool IsValid => Errors.Count == 0;
    }

    public class AdminImportRowResult
    {
        public int RowNumber { get; set; }
        public string Role { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public string ClassOrSubject { get; set; }
        /// <summary>"valid" | "error" | "created"</summary>
        public string Status { get; set; }
        public string Message { get; set; }
        public string ActivationCode { get; set; }
    }

    public class AdminImportResultViewModel
    {
        public string SchoolName { get; set; }
        public string SchoolYear { get; set; }
        public int TotalRows { get; set; }
        public int ValidRows { get; set; }
        public int ErrorRows { get; set; }
        public int CreatedRows { get; set; }
        public List<AdminImportRowResult> Rows { get; set; } = new List<AdminImportRowResult>();
        public string ActivationCodesXlsxBase64 { get; set; }
    }

    public class AdminImportLookup
    {
        public Dictionary<string, int> ClassIdsByName { get; } = new Dictionary<string, int>();
        public Dictionary<string, int> SubjectIdsByCode { get; } = new Dictionary<string, int>();
        public HashSet<string> ExistingUsernames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public void AddClass(int id, string name)
        {
            string key = AdminUserImport.Key(name);
            if (key.Length == 0) return;
            ClassIdsByName[key] = ClassIdsByName.ContainsKey(key) ? AdminUserImport.AmbiguousClass : id;
        }

        public void AddSubject(int id, string code)
        {
            string key = AdminUserImport.SubjectKey(code);
            if (key.Length > 0) SubjectIdsByCode[key] = id;
        }
    }

    public class AdminImportTemplateClass
    {
        public string ClassName { get; set; }
        public string Grade { get; set; }
        public string SchoolYear { get; set; }
    }

    public class AdminImportTemplateSubject
    {
        public string SubjectCode { get; set; }
        public string SubjectName { get; set; }
    }

    /// <summary>
    /// Đọc, kiểm tra và tạo tệp mẫu Excel nhập tài khoản; không truy cập cơ sở dữ liệu.
    /// </summary>
    public static class AdminUserImport
    {
        public const int MaxRows = 1000;
        public const int MaxFileBytes = 2 * 1024 * 1024;
        public const long MaxUncompressedBytes = 40L * 1024 * 1024;
        public const string DefaultPassword = "123456";
        public const string EmailDomain = "@itexam.online";
        public const string DataSheet = "DanhSach";
        public const string GuideSheet = "HuongDan";
        internal const int AmbiguousClass = -1;

        internal static readonly string[] Headers =
        {
            "STT", "Vai trò (HS/GV)", "Tên đăng nhập", "Họ và tên", "Lớp (học sinh)", "Mã môn (giáo viên)"
        };

        private static readonly Regex UsernamePattern = new Regex(@"^[A-Za-z0-9_.\-]{3,100}$", RegexOptions.Compiled);

        internal static string Key(string value)
        {
            return NormalizeWhitespace(value).ToUpperInvariant();
        }

        internal static string SubjectKey(string value)
        {
            return NormalizeSubjectText(value).ToUpperInvariant();
        }

        internal static string NormalizeSubjectText(string value)
        {
            return NormalizeWhitespace((value ?? string.Empty).Normalize(NormalizationForm.FormC));
        }

        private static string NormalizeWhitespace(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim(), @"\s+", " ");
        }

        public static UserRole? ParseRole(string text)
        {
            switch (Key(text))
            {
                case "HS":
                case "HỌC SINH":
                case "HOC SINH":
                    return UserRole.Student;
                case "GV":
                case "GIÁO VIÊN":
                case "GIAO VIEN":
                    return UserRole.Teacher;
                default:
                    return null;
            }
        }

        public static string GenerateEmail(UserRole role)
        {
            var bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            uint number = BitConverter.ToUInt32(bytes, 0) % 100000000u;
            string prefix = role == UserRole.Teacher ? "nak.gv." : "nak.hs.";
            return prefix + number.ToString("D8") + EmailDomain;
        }

        public static byte[] BuildActivationCodesWorkbook(IEnumerable<AdminImportRowResult> created)
        {
            using (var wb = new XLWorkbook())
            {
                var ws = wb.Worksheets.Add("MaKichHoat");
                string[] headers = { "Tên đăng nhập", "Họ và tên", "Vai trò", "Lớp / Mã môn", "Mã kích hoạt" };
                for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).SetValue(headers[c]);
                ws.Row(1).Style.Font.Bold = true;
                int r = 2;
                foreach (var row in created)
                {
                    string[] values = { row.Username, row.FullName, row.Role, row.ClassOrSubject, row.ActivationCode };
                    for (int c = 0; c < values.Length; c++)
                    {
                        var cell = ws.Cell(r, c + 1);
                        cell.Style.NumberFormat.Format = "@";
                        cell.SetValue(values[c] ?? string.Empty);
                        cell.DataType = XLDataType.Text;
                    }
                    r++;
                }
                ws.Columns(1, headers.Length).Width = 22;
                using (var ms = new MemoryStream())
                {
                    wb.SaveAs(ms);
                    return ms.ToArray();
                }
            }
        }

        public static byte[] BuildTemplate(string schoolName, string schoolYear,
            IEnumerable<AdminImportTemplateClass> classes, IEnumerable<AdminImportTemplateSubject> subjects)
        {
            using (var wb = new XLWorkbook())
            {
                var data = wb.Worksheets.Add(DataSheet);
                for (int i = 0; i < Headers.Length; i++)
                {
                    data.Cell(1, i + 1).Value = Headers[i];
                }
                var header = data.Range(1, 1, 1, Headers.Length);
                header.Style.Font.Bold = true;
                header.Style.Fill.BackgroundColor = XLColor.LightGreen;
                data.Range(2, 3, MaxRows + 1, 3).Style.NumberFormat.Format = "@";
                data.Range(2, 6, MaxRows + 1, 6).Style.NumberFormat.Format = "@";
                data.SheetView.FreezeRows(1);
                data.Columns(1, Headers.Length).Width = 22;
                data.Column(1).Width = 6;
                data.Column(4).Width = 30;

                var guide = wb.Worksheets.Add(GuideSheet);
                int r = 1;
                guide.Cell(r++, 1).Value = "HƯỚNG DẪN NHẬP TÀI KHOẢN TỪ EXCEL";
                guide.Cell(r++, 1).Value = "Trường: " + (schoolName ?? string.Empty) +
                    (string.IsNullOrWhiteSpace(schoolYear) ? string.Empty : " - Năm học: " + schoolYear);
                guide.Cell(r++, 1).Value = "1. Điền danh sách ở sheet \"" + DataSheet + "\", mỗi dòng một tài khoản, tối đa " + MaxRows + " dòng.";
                guide.Cell(r++, 1).Value = "2. Vai trò ghi HS (học sinh) hoặc GV (giáo viên). Học sinh bắt buộc có Lớp; giáo viên bắt buộc có Mã môn.";
                guide.Cell(r++, 1).Value = "3. Tên đăng nhập 3-100 ký tự: chữ không dấu, số, dấu chấm, gạch dưới, gạch ngang; không trùng tài khoản đã có.";
                guide.Cell(r++, 1).Value = "4. Không cần nhập email và mật khẩu: hệ thống tự tạo email và mã kích hoạt riêng cho từng tài khoản.";
                guide.Cell(r++, 1).Value = "5. Sau khi lưu, tải danh sách mã kích hoạt và phát riêng cho từng người; tài khoản chỉ đăng nhập được sau khi kích hoạt.";
                r++;
                guide.Cell(r++, 1).Value = "Ví dụ (không nhập các dòng này vào sheet " + DataSheet + "):";
                guide.Cell(r, 1).Value = "1"; guide.Cell(r, 2).Value = "HS"; guide.Cell(r, 3).Value = "hs.nguyenvana"; guide.Cell(r, 4).Value = "Nguyễn Văn A"; guide.Cell(r, 5).Value = "6A1"; r++;
                guide.Cell(r, 1).Value = "2"; guide.Cell(r, 2).Value = "GV"; guide.Cell(r, 3).Value = "gv.tranthib"; guide.Cell(r, 4).Value = "Trần Thị B"; guide.Cell(r, 6).Value = "TIN"; r++;
                r++;

                guide.Cell(r, 1).Value = "Lớp học"; guide.Cell(r, 2).Value = "Khối"; guide.Cell(r, 3).Value = "Năm học";
                guide.Range(r, 1, r, 3).Style.Font.Bold = true;
                r++;
                foreach (var c in classes ?? Enumerable.Empty<AdminImportTemplateClass>())
                {
                    guide.Cell(r, 1).Value = c.ClassName; guide.Cell(r, 2).Value = c.Grade; guide.Cell(r, 3).Value = c.SchoolYear; r++;
                }
                r++;

                guide.Cell(r, 1).Value = "Mã môn"; guide.Cell(r, 2).Value = "Tên môn";
                guide.Range(r, 1, r, 2).Style.Font.Bold = true;
                r++;
                foreach (var s in subjects ?? Enumerable.Empty<AdminImportTemplateSubject>())
                {
                    guide.Cell(r, 1).SetValue(s.SubjectCode ?? string.Empty); guide.Cell(r, 2).Value = s.SubjectName; r++;
                }
                guide.Columns(1, 6).Width = 20;
                guide.Cell(1, 1).Style.Font.Bold = true;

                using (var ms = new MemoryStream())
                {
                    wb.SaveAs(ms);
                    return ms.ToArray();
                }
            }
        }

        private static long UncompressedSize(Stream stream)
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
            {
                long total = 0;
                foreach (var entry in zip.Entries)
                {
                    total += entry.Length;
                    if (total > MaxUncompressedBytes) break;
                }
                return total;
            }
        }

        // ClosedXML 0.95 can return the unpadded numeric value for a custom
        // zero-only format. Preserve the visible subject code (e.g. 001 vs 1).
        private static string ReadSubjectCode(IXLCell cell)
        {
            string format = cell.Style.NumberFormat.Format;
            if (cell.DataType == XLDataType.Number && !string.IsNullOrEmpty(format) &&
                Regex.IsMatch(format, @"^0{1,64}$"))
            {
                double number = cell.GetValue<double>();
                if (number >= 0 && number == Math.Truncate(number))
                    return number.ToString(format, CultureInfo.InvariantCulture);
            }
            return cell.GetFormattedString().Trim();
        }

        public static model_Result<List<AdminImportRow>> Parse(Stream stream) => ParseCore(stream,null);

        // Durable path has already bounded compressed/expanded bytes. Limit
        // pathological sparse physical row traversal without changing legacy Parse.
        internal static model_Result<List<AdminImportRow>> ParseDurable(Stream stream) => ParseCore(stream,10001);

        private static model_Result<List<AdminImportRow>> ParseCore(Stream stream,int? maxPhysicalRow)
        {
            const string unreadable = "Không đọc được tệp. Vui lòng dùng tệp Excel .xlsx tải từ nút \"Tải tệp mẫu\".";
            if (!stream.CanSeek)
            {
                var copy = new MemoryStream();
                stream.CopyTo(copy);
                stream = copy;
            }
            stream.Position = 0;
            try
            {
                if (UncompressedSize(stream) > MaxUncompressedBytes)
                    return model_Result<List<AdminImportRow>>.Fail("Tệp có dữ liệu quá lớn. Mỗi tệp tối đa " + MaxRows + " tài khoản.");
            }
            catch (Exception)
            {
                return model_Result<List<AdminImportRow>>.Fail(unreadable);
            }
            stream.Position = 0;

            XLWorkbook wb;
            try
            {
                wb = new XLWorkbook(stream);
            }
            catch (Exception)
            {
                return model_Result<List<AdminImportRow>>.Fail(unreadable);
            }

            using (wb)
            {
                var ws = wb.Worksheets.FirstOrDefault(w => w.Name == DataSheet) ?? wb.Worksheets.FirstOrDefault();
                if (ws == null || Key(ws.Cell(1, 3).GetFormattedString()) != Key(Headers[2]) ||
                    Key(ws.Cell(1, 4).GetFormattedString()) != Key(Headers[3]))
                {
                    return model_Result<List<AdminImportRow>>.Fail("Tệp không đúng mẫu: sheet \"" + DataSheet + "\" phải có các cột " + string.Join(", ", Headers) + ".");
                }

                var rows = new List<AdminImportRow>();
                int last = ws.LastRowUsed()?.RowNumber() ?? 1;
                if (maxPhysicalRow.HasValue && last > maxPhysicalRow.Value)
                    return model_Result<List<AdminImportRow>>.Fail("Tệp có vùng dòng dữ liệu quá lớn. Vui lòng bỏ các dòng trống dư thừa và thử lại.");
                for (int r = 2; r <= last; r++)
                {
                    var row = new AdminImportRow
                    {
                        RowNumber = r,
                        RoleText = ws.Cell(r, 2).GetFormattedString().Trim(),
                        Username = ws.Cell(r, 3).GetFormattedString().Trim(),
                        FullName = Regex.Replace(ws.Cell(r, 4).GetFormattedString().Trim(), @"\s+", " "),
                        ClassName = ws.Cell(r, 5).GetFormattedString().Trim(),
                        SubjectCode = ReadSubjectCode(ws.Cell(r, 6))
                    };
                    if (row.RoleText.Length + row.Username.Length + row.FullName.Length + row.ClassName.Length + row.SubjectCode.Length == 0)
                        continue;

                    rows.Add(row);
                    if (rows.Count > MaxRows)
                    {
                        return model_Result<List<AdminImportRow>>.Fail("Tệp có hơn " + MaxRows + " tài khoản. Vui lòng chia thành nhiều tệp.");
                    }
                }

                if (rows.Count == 0)
                {
                    return model_Result<List<AdminImportRow>>.Fail("Tệp chưa có dòng tài khoản nào.");
                }

                return model_Result<List<AdminImportRow>>.Success(rows, "Đã đọc " + rows.Count + " dòng.");
            }
        }

        public static void Validate(IList<AdminImportRow> rows, AdminImportLookup lookup)
        {
            var firstRowByUsername = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                row.Errors.Clear();
                row.Role = ParseRole(row.RoleText);
                row.ClassId = null;
                row.SubjectId = null;

                if (!row.Role.HasValue)
                    row.Errors.Add("Vai trò phải là HS hoặc GV.");

                if (string.IsNullOrEmpty(row.Username))
                {
                    row.Errors.Add("Thiếu tên đăng nhập.");
                }
                else if (!UsernamePattern.IsMatch(row.Username))
                {
                    row.Errors.Add("Tên đăng nhập chỉ gồm chữ không dấu, số, dấu chấm, gạch dưới, gạch ngang (3-100 ký tự).");
                }
                else if (lookup.ExistingUsernames.Contains(row.Username))
                {
                    row.Errors.Add("Tên đăng nhập \"" + row.Username + "\" đã tồn tại.");
                }
                else if (firstRowByUsername.TryGetValue(row.Username, out int firstRow))
                {
                    row.Errors.Add("Tên đăng nhập \"" + row.Username + "\" bị trùng với dòng " + firstRow + ".");
                }
                else
                {
                    firstRowByUsername[row.Username] = row.RowNumber;
                }

                if (string.IsNullOrEmpty(row.FullName))
                    row.Errors.Add("Thiếu họ và tên.");
                else if (row.FullName.Length > 150)
                    row.Errors.Add("Họ và tên tối đa 150 ký tự.");

                if (row.Role == UserRole.Student)
                {
                    if (string.IsNullOrEmpty(row.ClassName))
                        row.Errors.Add("Học sinh phải có lớp.");
                    else if (!lookup.ClassIdsByName.TryGetValue(Key(row.ClassName), out int classId))
                        row.Errors.Add("Lớp \"" + row.ClassName + "\" không có trong trường và năm học đã chọn.");
                    else if (classId == AmbiguousClass)
                        row.Errors.Add("Có nhiều lớp tên \"" + row.ClassName + "\" trong năm học đã chọn.");
                    else
                        row.ClassId = classId;
                }
                else if (row.Role == UserRole.Teacher)
                {
                    if (string.IsNullOrEmpty(row.SubjectCode))
                        row.Errors.Add("Giáo viên phải có mã môn.");
                    else if (!lookup.SubjectIdsByCode.TryGetValue(SubjectKey(row.SubjectCode), out int subjectId))
                        row.Errors.Add("Mã môn \"" + row.SubjectCode + "\" không tồn tại.");
                    else
                        row.SubjectId = subjectId;
                }
            }
        }

        public static AdminImportRowResult ToResult(AdminImportRow row)
        {
            return new AdminImportRowResult
            {
                RowNumber = row.RowNumber,
                Role = row.Role == UserRole.Teacher ? "Giáo viên" : row.Role == UserRole.Student ? "Học sinh" : row.RoleText,
                Username = row.Username,
                FullName = row.FullName,
                ClassOrSubject = row.Role == UserRole.Teacher ? row.SubjectCode : row.ClassName,
                Status = row.IsValid ? "valid" : "error",
                Message = row.IsValid ? "Hợp lệ" : string.Join(" ", row.Errors)
            };
        }
    }
}
