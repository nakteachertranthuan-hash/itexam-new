using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Admin;

namespace itexam_v2.Services.Admin
{
    public class RolloverStudentSnapshot
    {
        public int StudentId { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public int? SchoolId { get; set; }
        public int? ClassId { get; set; }
        public string ClassName { get; set; }
        public GradeLevel? Grade { get; set; }
        public string SchoolYear { get; set; }
        public bool IsActive { get; set; }
    }

    public class RolloverClassSnapshot
    {
        public int ClassId { get; set; }
        public int SchoolId { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>
    /// Xử lý thuần (không phụ thuộc DB) cho quy trình kết thúc năm học &amp; chuyển lớp:
    /// tạo/đọc file Excel mẫu, gợi ý lớp đích, kiểm tra hợp lệ và tạo bản xem trước.
    /// </summary>
    public static class SchoolYearRollover
    {
        public const int MaxRows = 1500;
        public const int MaxFileBytes = 2 * 1024 * 1024;
        public const long MaxUncompressedBytes = 40L * 1024 * 1024;
        public const string DataSheet = "ChuyenLop";
        public const string GuideSheet = "HuongDan";

        private static readonly Regex SchoolYearRegex = new Regex(@"^\s*(\d{4})\s*-\s*(\d{4})\s*$", RegexOptions.Compiled);

        public static string SuggestNextSchoolYear(string currentSchoolYear)
        {
            if (!string.IsNullOrWhiteSpace(currentSchoolYear))
            {
                var match = SchoolYearRegex.Match(currentSchoolYear);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, out int y1) &&
                    int.TryParse(match.Groups[2].Value, out int y2))
                {
                    return $"{y1 + 1}-{y2 + 1}";
                }
            }

            int nowYear = DateTime.Now.Year;
            return $"{nowYear}-{nowYear + 1}";
        }

        public static string SuggestNextClassName(string sourceClassName, GradeLevel sourceGrade)
        {
            if (string.IsNullOrWhiteSpace(sourceClassName)) return null;
            string trimmed = sourceClassName.Trim();
            string gradePrefix = ((int)sourceGrade).ToString(CultureInfo.InvariantCulture);
            if (trimmed.StartsWith(gradePrefix, StringComparison.Ordinal) && (int)sourceGrade < (int)GradeLevel.Grade12)
            {
                return ((int)sourceGrade + 1).ToString(CultureInfo.InvariantCulture) + trimmed.Substring(gradePrefix.Length);
            }
            return null;
        }

        public static int? SuggestTargetClassId(
            RolloverClassSnapshot sourceClass,
            IReadOnlyList<RolloverClassSnapshot> targetClasses)
        {
            if (sourceClass == null || targetClasses == null || targetClasses.Count == 0) return null;
            if (sourceClass.Grade == GradeLevel.Grade9) return null;

            GradeLevel nextGrade = (GradeLevel)((int)sourceClass.Grade + 1);
            var candidates = targetClasses
                .Where(c => c.IsActive && c.ClassId != sourceClass.ClassId && c.Grade == nextGrade)
                .ToList();

            if (candidates.Count == 0) return null;

            string suggestedName = SuggestNextClassName(sourceClass.ClassName, sourceClass.Grade);
            if (!string.IsNullOrWhiteSpace(suggestedName))
            {
                var exact = candidates.FirstOrDefault(c =>
                    string.Equals(c.ClassName.Trim(), suggestedName, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact.ClassId;
            }

            return candidates.Count == 1 ? (int?)candidates[0].ClassId : null;
        }

        public static string GetActionLabel(ClassRolloverAction action)
        {
            switch (action)
            {
                case ClassRolloverAction.Promote: return "Lên lớp";
                case ClassRolloverAction.Retain: return "Ở lại lớp";
                case ClassRolloverAction.Graduate: return "Tốt nghiệp (Khóa TK)";
                case ClassRolloverAction.Transfer: return "Chuyển lớp khác";
                default: return "Giữ nguyên";
            }
        }

        public static string GetHistoryStatusLabel(StudentClassHistoryStatus status)
        {
            switch (status)
            {
                case StudentClassHistoryStatus.Active: return "Đang học";
                case StudentClassHistoryStatus.Promoted: return "Đã lên lớp";
                case StudentClassHistoryStatus.Retained: return "Ở lại lớp";
                case StudentClassHistoryStatus.Graduated: return "Đã tốt nghiệp";
                case StudentClassHistoryStatus.Transferred: return "Đã chuyển lớp";
                default: return status.ToString();
            }
        }

        public static StudentClassHistoryStatus MapClosingStatus(ClassRolloverAction action)
        {
            switch (action)
            {
                case ClassRolloverAction.Promote: return StudentClassHistoryStatus.Promoted;
                case ClassRolloverAction.Retain: return StudentClassHistoryStatus.Retained;
                case ClassRolloverAction.Graduate: return StudentClassHistoryStatus.Graduated;
                case ClassRolloverAction.Transfer: return StudentClassHistoryStatus.Transferred;
                default: return StudentClassHistoryStatus.Active;
            }
        }

        public static bool TryParseAction(string raw, out ClassRolloverAction action)
        {
            action = ClassRolloverAction.Keep;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string norm = NormalizeKey(raw);
            switch (norm)
            {
                case "lenlop":
                case "promote":
                case "1":
                    action = ClassRolloverAction.Promote;
                    return true;
                case "olailop":
                case "retain":
                case "luuban":
                case "2":
                    action = ClassRolloverAction.Retain;
                    return true;
                case "totnghiep":
                case "graduate":
                case "ratruong":
                case "3":
                    action = ClassRolloverAction.Graduate;
                    return true;
                case "chuyenlop":
                case "chuyenlopkhac":
                case "transfer":
                case "4":
                    action = ClassRolloverAction.Transfer;
                    return true;
                case "giunguyen":
                case "keep":
                case "boqua":
                case "0":
                    action = ClassRolloverAction.Keep;
                    return true;
                default:
                    return false;
            }
        }

        public static string NormalizeKey(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string formD = text.Trim().Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(formD.Length);
            foreach (char ch in formD)
            {
                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat == UnicodeCategory.NonSpacingMark) continue;
                char c = ch == 'đ' || ch == 'Đ' ? 'd' : char.ToLowerInvariant(ch);
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        public static byte[] BuildTemplateWorkbook(
            string schoolName,
            string targetSchoolYear,
            IReadOnlyList<RolloverSourceStudentItem> students,
            IReadOnlyList<RolloverClassOption> targetClasses)
        {
            var classById = (targetClasses ?? new List<RolloverClassOption>())
                .ToDictionary(c => c.Id, c => c);

            using (var wb = new XLWorkbook())
            {
                var ws = wb.Worksheets.Add(DataSheet);
                string[] headers =
                {
                    "Username",
                    "Họ và tên (tham khảo)",
                    "Lớp hiện tại (tham khảo)",
                    "Hành động",
                    "Lớp mới",
                    "Năm học mới",
                    "Ghi chú"
                };

                for (int i = 0; i < headers.Length; i++)
                {
                    var cell = ws.Cell(1, i + 1);
                    cell.Value = headers[i];
                    cell.Style.Font.Bold = true;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E8F0FE");
                    cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                }

                int row = 2;
                if (students != null && students.Count > 0)
                {
                    foreach (var st in students)
                    {
                        string actionCode = st.SuggestedAction == ClassRolloverAction.Graduate
                            ? "TotNghiep"
                            : "LenLop";
                        string targetName = st.SuggestedTargetClassId.HasValue &&
                            classById.TryGetValue(st.SuggestedTargetClassId.Value, out var tc)
                            ? tc.ClassName
                            : string.Empty;

                        ws.Cell(row, 1).Value = st.Username ?? string.Empty;
                        ws.Cell(row, 2).Value = st.FullName ?? string.Empty;
                        ws.Cell(row, 3).Value = st.SourceClassName ?? string.Empty;
                        ws.Cell(row, 4).Value = actionCode;
                        ws.Cell(row, 5).Value = targetName;
                        ws.Cell(row, 6).Value = actionCode == "TotNghiep" ? string.Empty : (targetSchoolYear ?? string.Empty);
                        ws.Cell(row, 7).Value = string.Empty;
                        row++;
                    }
                }
                else
                {
                    ws.Cell(2, 1).Value = "hs_nguyenvana";
                    ws.Cell(2, 2).Value = "Nguyễn Văn A";
                    ws.Cell(2, 3).Value = "6A1";
                    ws.Cell(2, 4).Value = "LenLop";
                    ws.Cell(2, 5).Value = "7A1";
                    ws.Cell(2, 6).Value = targetSchoolYear ?? SuggestNextSchoolYear(null);
                    ws.Cell(2, 7).Value = "Ví dụ lên lớp";
                }

                ws.Columns().AdjustToContents();

                var guide = wb.Worksheets.Add(GuideSheet);
                guide.Cell(1, 1).Value = "HƯỚNG DẪN CHUYỂN LỚP / KẾT THÚC NĂM HỌC - " + (schoolName ?? "ITExam");
                guide.Cell(1, 1).Style.Font.Bold = true;
                guide.Cell(3, 1).Value = "Mã hành động hợp lệ (cột Hành động):";
                guide.Cell(3, 1).Style.Font.Bold = true;
                guide.Cell(4, 1).Value = "LenLop";
                guide.Cell(4, 2).Value = "Lên lớp (yêu cầu Lớp mới thuộc khối cao hơn)";
                guide.Cell(5, 1).Value = "OLaiLop";
                guide.Cell(5, 2).Value = "Ở lại lớp (yêu cầu Lớp mới cùng khối ở năm học mới)";
                guide.Cell(6, 1).Value = "TotNghiep";
                guide.Cell(6, 2).Value = "Tốt nghiệp / Ra trường (gỡ khỏi lớp và KHÓA đăng nhập tài khoản)";
                guide.Cell(7, 1).Value = "ChuyenLop";
                guide.Cell(7, 2).Value = "Chuyển sang lớp khác trong trường";
                guide.Cell(8, 1).Value = "GiuNguyen";
                guide.Cell(8, 2).Value = "Bỏ qua, giữ nguyên lớp hiện tại";

                guide.Cell(10, 1).Value = "Danh sách lớp đích đang hoạt động:";
                guide.Cell(10, 1).Style.Font.Bold = true;
                guide.Cell(11, 1).Value = "Tên lớp";
                guide.Cell(11, 2).Value = "Khối";
                guide.Cell(11, 3).Value = "Năm học";
                guide.Range(11, 1, 11, 3).Style.Font.Bold = true;

                int gRow = 12;
                if (targetClasses != null)
                {
                    foreach (var cls in targetClasses)
                    {
                        guide.Cell(gRow, 1).Value = cls.ClassName;
                        guide.Cell(gRow, 2).Value = "Khối " + (int)cls.Grade;
                        guide.Cell(gRow, 3).Value = cls.SchoolYear;
                        gRow++;
                    }
                }
                guide.Columns().AdjustToContents();

                using (var ms = new MemoryStream())
                {
                    wb.SaveAs(ms);
                    return ms.ToArray();
                }
            }
        }

        public static List<RolloverItemInputModel> ParseExcelStream(
            Stream stream,
            string defaultTargetSchoolYear,
            out string fatalError)
        {
            fatalError = null;
            var result = new List<RolloverItemInputModel>();

            if (stream == null || !stream.CanRead)
            {
                fatalError = "Không đọc được tệp Excel tải lên.";
                return result;
            }

            if (stream.CanSeek && stream.Length > MaxFileBytes)
            {
                fatalError = $"Tệp Excel vượt quá dung lượng tối đa {MaxFileBytes / (1024 * 1024)} MB.";
                return result;
            }

            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                if (buffer.Length == 0)
                {
                    fatalError = "Tệp Excel trống.";
                    return result;
                }
                if (buffer.Length > MaxFileBytes)
                {
                    fatalError = $"Tệp Excel vượt quá dung lượng tối đa {MaxFileBytes / (1024 * 1024)} MB.";
                    return result;
                }

                // Kiểm tra chống zip-bomb
                buffer.Position = 0;
                try
                {
                    using (var archive = new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: true))
                    {
                        long totalUncompressed = 0;
                        foreach (var entry in archive.Entries)
                        {
                            totalUncompressed += entry.Length;
                            if (totalUncompressed > MaxUncompressedBytes)
                            {
                                fatalError = "Tệp Excel không hợp lệ hoặc vượt ngưỡng giải nén an toàn.";
                                return result;
                            }
                        }
                    }
                }
                catch
                {
                    fatalError = "Tệp tải lên không phải định dạng Excel (.xlsx) hợp lệ.";
                    return result;
                }

                buffer.Position = 0;
                try
                {
                    using (var wb = new XLWorkbook(buffer))
                    {
                        var ws = wb.Worksheets.FirstOrDefault(w =>
                            string.Equals(w.Name, DataSheet, StringComparison.OrdinalIgnoreCase))
                            ?? wb.Worksheets.FirstOrDefault();

                        if (ws == null)
                        {
                            fatalError = "Tệp Excel không có trang tính nào.";
                            return result;
                        }

                        var lastRowUsed = ws.LastRowUsed();
                        if (lastRowUsed == null || lastRowUsed.RowNumber() < 2)
                        {
                            fatalError = "Tệp Excel chưa có dòng dữ liệu học sinh nào.";
                            return result;
                        }

                        int lastRow = lastRowUsed.RowNumber();
                        for (int r = 2; r <= lastRow; r++)
                        {
                            string username = ws.Cell(r, 1).GetString().Trim();
                            string actionText = ws.Cell(r, 4).GetString().Trim();
                            string targetClassName = ws.Cell(r, 5).GetString().Trim();
                            string targetYear = ws.Cell(r, 6).GetString().Trim();
                            string note = ws.Cell(r, 7).GetString().Trim();

                            if (string.IsNullOrWhiteSpace(username) &&
                                string.IsNullOrWhiteSpace(actionText) &&
                                string.IsNullOrWhiteSpace(targetClassName))
                            {
                                continue;
                            }

                            if (result.Count >= MaxRows)
                            {
                                fatalError = $"Danh sách vượt quá giới hạn tối đa {MaxRows} học sinh mỗi lần chuyển.";
                                return new List<RolloverItemInputModel>();
                            }

                            bool parsedAction = TryParseAction(actionText, out var action);
                            result.Add(new RolloverItemInputModel
                            {
                                RowNumber = r,
                                Username = username,
                                Action = parsedAction ? action : (ClassRolloverAction)(-1),
                                TargetClassName = targetClassName,
                                TargetSchoolYear = string.IsNullOrWhiteSpace(targetYear) ? defaultTargetSchoolYear : targetYear,
                                Note = string.IsNullOrWhiteSpace(note) ? null : (note.Length > 500 ? note.Substring(0, 500) : note)
                            });
                        }
                    }
                }
                catch
                {
                    fatalError = "Không thể đọc nội dung tệp Excel (.xlsx). Vui lòng tải lại file mẫu chuẩn.";
                    return new List<RolloverItemInputModel>();
                }
            }

            if (result.Count == 0)
            {
                fatalError = "Không tìm thấy dòng học sinh nào trong tệp Excel.";
            }

            return result;
        }

        public static RolloverPreviewResultViewModel BuildPreview(
            string schoolName,
            int schoolId,
            int? restrictSourceClassId,
            string defaultTargetSchoolYear,
            IReadOnlyList<RolloverItemInputModel> items,
            IReadOnlyList<RolloverStudentSnapshot> schoolStudents,
            IReadOnlyList<RolloverClassSnapshot> schoolClasses)
        {
            var preview = new RolloverPreviewResultViewModel
            {
                SchoolName = schoolName
            };

            if (items == null || items.Count == 0)
            {
                return preview;
            }

            var studentsById = (schoolStudents ?? new List<RolloverStudentSnapshot>())
                .ToDictionary(s => s.StudentId);
            var studentsByUsername = (schoolStudents ?? new List<RolloverStudentSnapshot>())
                .Where(s => !string.IsNullOrWhiteSpace(s.Username))
                .GroupBy(s => s.Username.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var classesById = (schoolClasses ?? new List<RolloverClassSnapshot>())
                .ToDictionary(c => c.ClassId);

            var seenStudentIds = new HashSet<int>();
            int seq = 0;

            foreach (var rawItem in items)
            {
                seq++;
                int rowNum = rawItem.RowNumber > 0 ? rawItem.RowNumber : seq;
                var row = new RolloverPreviewRowResult
                {
                    RowNumber = rowNum,
                    StudentId = rawItem.StudentId,
                    Username = rawItem.Username?.Trim(),
                    Action = rawItem.Action,
                    ActionLabel = Enum.IsDefined(typeof(ClassRolloverAction), rawItem.Action)
                        ? GetActionLabel(rawItem.Action)
                        : "Không hợp lệ",
                    Note = string.IsNullOrWhiteSpace(rawItem.Note) ? null : rawItem.Note.Trim()
                };

                // 1. Tìm học sinh trong trường
                RolloverStudentSnapshot student = null;
                if (rawItem.StudentId.HasValue && rawItem.StudentId.Value > 0)
                {
                    studentsById.TryGetValue(rawItem.StudentId.Value, out student);
                }
                else if (!string.IsNullOrWhiteSpace(row.Username))
                {
                    studentsByUsername.TryGetValue(row.Username, out student);
                }

                if (student == null || student.SchoolId != schoolId)
                {
                    row.Status = "error";
                    row.Message = string.IsNullOrWhiteSpace(row.Username)
                        ? "Thiếu tên đăng nhập (Username) học sinh."
                        : $"Không tìm thấy học sinh '{row.Username}' trong trường đang chọn.";
                    preview.Rows.Add(row);
                    continue;
                }

                row.StudentId = student.StudentId;
                row.Username = student.Username;
                row.FullName = student.FullName;
                row.SourceClassId = student.ClassId;
                row.SourceClassName = student.ClassName ?? "(Chưa có lớp)";
                row.SourceGrade = student.Grade;
                row.SourceSchoolYear = student.SchoolYear;

                if (!seenStudentIds.Add(student.StudentId))
                {
                    row.Status = "error";
                    row.Message = $"Học sinh '{student.Username}' bị trùng lặp trong danh sách chuyển lớp.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (restrictSourceClassId.HasValue && restrictSourceClassId.Value > 0 &&
                    student.ClassId != restrictSourceClassId.Value)
                {
                    row.Status = "error";
                    row.Message = $"Học sinh '{student.Username}' hiện không thuộc lớp nguồn đang chọn.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (!Enum.IsDefined(typeof(ClassRolloverAction), rawItem.Action))
                {
                    row.Status = "error";
                    row.Message = "Hành động không hợp lệ. Dùng: LenLop, OLaiLop, TotNghiep, ChuyenLop hoặc GiuNguyen.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (rawItem.Action == ClassRolloverAction.Keep)
                {
                    row.Status = "skip";
                    row.Message = "Giữ nguyên lớp hiện tại.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (rawItem.Action == ClassRolloverAction.Graduate)
                {
                    if (rawItem.TargetClassId.HasValue || !string.IsNullOrWhiteSpace(rawItem.TargetClassName))
                    {
                        row.Status = "error";
                        row.Message = "Hành động Tốt nghiệp không chọn lớp mới (để trống cột Lớp mới).";
                        preview.Rows.Add(row);
                        continue;
                    }

                    row.WillLockAccount = true;
                    row.Status = "valid";
                    row.Message = student.ClassId.HasValue
                        ? $"Tốt nghiệp từ {student.ClassName} ({student.SchoolYear}) — gỡ khỏi lớp và khóa đăng nhập."
                        : "Đánh dấu tốt nghiệp và khóa đăng nhập tài khoản.";
                    preview.Rows.Add(row);
                    continue;
                }

                // 2. Xác định lớp đích cho Promote / Retain / Transfer
                RolloverClassSnapshot targetClass = ResolveTargetClass(
                    rawItem,
                    defaultTargetSchoolYear,
                    classesById,
                    schoolClasses,
                    out string targetError);

                if (targetClass == null)
                {
                    row.Status = "error";
                    row.Message = targetError ?? "Chưa chọn lớp đích hợp lệ.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (!targetClass.IsActive)
                {
                    row.Status = "error";
                    row.Message = $"Lớp đích '{targetClass.ClassName}' ({targetClass.SchoolYear}) đang bị khóa.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (student.ClassId.HasValue && targetClass.ClassId == student.ClassId.Value)
                {
                    row.Status = "error";
                    row.Message = $"Lớp đích '{targetClass.ClassName}' ({targetClass.SchoolYear}) trùng với lớp hiện tại.";
                    preview.Rows.Add(row);
                    continue;
                }

                if (rawItem.Action == ClassRolloverAction.Promote && student.Grade.HasValue &&
                    (int)targetClass.Grade <= (int)student.Grade.Value)
                {
                    row.Status = "error";
                    row.Message = $"Lên lớp yêu cầu lớp đích có khối lớn hơn Khối {(int)student.Grade.Value} (đang chọn {targetClass.ClassName} - Khối {(int)targetClass.Grade}).";
                    preview.Rows.Add(row);
                    continue;
                }

                if (rawItem.Action == ClassRolloverAction.Retain && student.Grade.HasValue &&
                    targetClass.Grade != student.Grade.Value)
                {
                    row.Status = "error";
                    row.Message = $"Ở lại lớp yêu cầu lớp đích cùng Khối {(int)student.Grade.Value} (đang chọn {targetClass.ClassName} - Khối {(int)targetClass.Grade}).";
                    preview.Rows.Add(row);
                    continue;
                }

                row.TargetClassId = targetClass.ClassId;
                row.TargetClassName = targetClass.ClassName;
                row.TargetGrade = targetClass.Grade;
                row.TargetSchoolYear = targetClass.SchoolYear;
                row.Status = "valid";
                row.Message = $"{row.SourceClassName} ({row.SourceSchoolYear ?? "-"}) → {targetClass.ClassName} ({targetClass.SchoolYear})";
                preview.Rows.Add(row);
            }

            preview.TotalRows = preview.Rows.Count;
            preview.ValidRows = preview.Rows.Count(r => r.Status == "valid");
            preview.SkipRows = preview.Rows.Count(r => r.Status == "skip");
            preview.ErrorRows = preview.Rows.Count(r => r.Status == "error");
            preview.PromoteCount = preview.Rows.Count(r => r.Status == "valid" && r.Action == ClassRolloverAction.Promote);
            preview.RetainCount = preview.Rows.Count(r => r.Status == "valid" && r.Action == ClassRolloverAction.Retain);
            preview.GraduateCount = preview.Rows.Count(r => r.Status == "valid" && r.Action == ClassRolloverAction.Graduate);
            preview.TransferCount = preview.Rows.Count(r => r.Status == "valid" && r.Action == ClassRolloverAction.Transfer);

            return preview;
        }

        private static RolloverClassSnapshot ResolveTargetClass(
            RolloverItemInputModel item,
            string defaultTargetSchoolYear,
            Dictionary<int, RolloverClassSnapshot> classesById,
            IReadOnlyList<RolloverClassSnapshot> allClasses,
            out string error)
        {
            error = null;
            if (item.TargetClassId.HasValue && item.TargetClassId.Value > 0)
            {
                if (classesById.TryGetValue(item.TargetClassId.Value, out var byId))
                {
                    return byId;
                }
                error = "Lớp đích không tồn tại trong trường đang chọn.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(item.TargetClassName))
            {
                error = "Chưa chỉ định lớp đích.";
                return null;
            }

            string targetName = item.TargetClassName.Trim();
            string targetYear = !string.IsNullOrWhiteSpace(item.TargetSchoolYear)
                ? item.TargetSchoolYear.Trim()
                : (defaultTargetSchoolYear ?? string.Empty).Trim();

            var matches = (allClasses ?? new List<RolloverClassSnapshot>())
                .Where(c => string.Equals(c.ClassName.Trim(), targetName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!string.IsNullOrWhiteSpace(targetYear))
            {
                matches = matches
                    .Where(c => string.Equals((c.SchoolYear ?? string.Empty).Trim(), targetYear, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (matches.Count == 0)
            {
                error = string.IsNullOrWhiteSpace(targetYear)
                    ? $"Không tìm thấy lớp đích '{targetName}'."
                    : $"Không tìm thấy lớp đích '{targetName}' thuộc năm học '{targetYear}'.";
                return null;
            }

            if (matches.Count > 1)
            {
                error = $"Có nhiều lớp cùng tên '{targetName}'. Vui lòng ghi rõ cột Năm học mới.";
                return null;
            }

            return matches[0];
        }
    }
}
