using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Dashboard;

namespace itexam_v2.Services.Exams
{
    public static class ExamPracticeGradeWorkbook
    {
        public const string DataSheet = "NhapDiem";
        public const string GuideSheet = "HuongDan";
        public const int MaxFileBytes = 2 * 1024 * 1024;
        public const long MaxUncompressedBytes = 40L * 1024 * 1024;
        public const int MaxRows = 1000;
        public const int MaxWorksheetRows = 5000;
        public const int MaxFeedbackLength = 2000;

        public static readonly string[] Headers =
        {
            "ID",
            "Tên tệp bài làm",
            "Nhận xét chi tiết",
            "Điểm"
        };

        private static readonly string[] KnownExtensions =
        {
            ".docx", ".doc", ".xlsx", ".xls", ".pptx", ".ppt",
            ".pdf", ".png", ".jpg", ".jpeg", ".gdoc", ".gsheet", ".gslides"
        };

        private static readonly Regex SubmissionFileNameRegex = new Regex(
            @"^\[Thi\s*#(\d+)\]_(.+)_Cau(\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string BuildSubmissionFileName(int attemptId, string studentFullName, int questionId)
        {
            return $"[Thi #{attemptId}]_{studentFullName}_Cau{questionId}";
        }

        public static bool TryParseSubmissionFileName(string rawFileName, out int attemptId, out string studentName, out int questionId)
        {
            attemptId = -1;
            studentName = null;
            questionId = -1;
            if (string.IsNullOrWhiteSpace(rawFileName))
                return false;

            string trimmed = rawFileName.Trim();
            foreach (string ext in KnownExtensions)
            {
                if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed.Substring(0, trimmed.Length - ext.Length).Trim();
                    break;
                }
            }

            var match = SubmissionFileNameRegex.Match(trimmed);
            if (!match.Success)
            {
                int dot = trimmed.LastIndexOf('.');
                if (dot > 0)
                    match = SubmissionFileNameRegex.Match(trimmed.Substring(0, dot));
            }
            if (!match.Success)
                return false;

            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out attemptId) || attemptId < 0)
                return false;
            if (!int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out questionId) || questionId <= 0)
                return false;

            studentName = match.Groups[2].Value.Trim();
            return studentName.Length > 0;
        }

        public static string TemplateFileName(string examTitle, DateTime now)
        {
            string normalized = (examTitle ?? string.Empty).Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (char c in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(c < 128 && char.IsLetterOrDigit(c) ? c : '_');
            }
            string slug = string.Join("_", sb.ToString().Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries));
            if (slug.Length > 50) slug = slug.Substring(0, 50);
            return "Mau_nhap_diem_thuc_hanh_" + (slug.Length > 0 ? slug + "_" : "") + now.ToString("yyyyMMdd") + ".xlsx";
        }

        public static byte[] BuildTemplate(int examId, string examTitle, string scopeLabel, IEnumerable<PracticeGradeTemplateRow> rows)
        {
            var rowList = (rows ?? Enumerable.Empty<PracticeGradeTemplateRow>()).ToList();
            using (var wb = new XLWorkbook())
            {
                var ws = wb.Worksheets.Add(DataSheet);
                for (int c = 0; c < Headers.Length; c++)
                {
                    ws.Cell(1, c + 1).SetValue(Headers[c]);
                }
                var header = ws.Range(1, 1, 1, Headers.Length);
                header.Style.Font.Bold = true;
                header.Style.Fill.BackgroundColor = XLColor.LightGreen;
                ws.SheetView.FreezeRows(1);

                int r = 2;
                foreach (var item in rowList)
                {
                    ws.Cell(r, 1).SetValue(item.ExamId);
                    SetText(ws.Cell(r, 2), item.FileName);
                    SetText(ws.Cell(r, 3), item.ExistingFeedback ?? string.Empty);
                    if (item.ExistingScore.HasValue)
                        ws.Cell(r, 4).SetValue(item.ExistingScore.Value);
                    else
                        ws.Cell(r, 4).Clear();
                    r++;
                }

                int formatEndRow = Math.Max(r + 20, 50);
                ws.Range(2, 2, formatEndRow, 3).Style.NumberFormat.Format = "@";
                ws.Column(1).Width = 10;
                ws.Column(2).Width = 44;
                ws.Column(3).Width = 50;
                ws.Column(4).Width = 12;

                var guide = wb.Worksheets.Add(GuideSheet);
                int g = 1;
                guide.Cell(g++, 1).SetValue("HƯỚNG DẪN NHẬP ĐIỂM THỰC HÀNH TỪ EXCEL");
                guide.Cell(1, 1).Style.Font.Bold = true;
                guide.Cell(g++, 1).SetValue($"Đề kiểm tra: #{examId} - {examTitle}");
                if (!string.IsNullOrWhiteSpace(scopeLabel))
                    guide.Cell(g++, 1).SetValue($"Phạm vi tệp mẫu: {scopeLabel}");
                g++;
                guide.Cell(g++, 1).SetValue("1. Điền dữ liệu ở sheet \"" + DataSheet + "\" (tối đa " + MaxRows + " dòng), không đổi thứ tự 4 cột:");
                guide.Cell(g++, 1).SetValue("   - Cột 1 (ID): Mã đề kiểm tra (giữ nguyên số ID của đề).");
                guide.Cell(g++, 1).SetValue("   - Cột 2 (Tên tệp bài làm): Tên tệp thực hành đã nộp theo chuẩn [Thi #MaLuot]_HoTen_Cau{MaCau} (có thể kèm đuôi .docx/.xlsx/.pptx/.pdf/.png).");
                guide.Cell(g++, 1).SetValue("   - Cột 3 (Nhận xét chi tiết): Nhận xét theo từng ý trừ điểm (tối đa " + MaxFeedbackLength + " ký tự).");
                guide.Cell(g++, 1).SetValue("   - Cột 4 (Điểm): Điểm câu thực hành, chấp nhận dấu chấm (2.5) hoặc dấu phẩy (2,5), tối đa 3 chữ số thập phân.");
                guide.Cell(g++, 1).SetValue("2. Dòng để trống cả Điểm và Nhận xét sẽ được tự động bỏ qua (tiện khi chấm từng đợt).");
                guide.Cell(g++, 1).SetValue("3. Không sửa cột ID và Tên tệp bài làm để hệ thống khớp chính xác từng học sinh và từng câu.");

                var distinctQuestions = rowList
                    .GroupBy(x => new { x.QuestionId, x.DisplayOrder, x.MaxScore })
                    .OrderBy(x => x.Key.DisplayOrder)
                    .ThenBy(x => x.Key.QuestionId)
                    .ToList();
                if (distinctQuestions.Count > 0)
                {
                    g++;
                    guide.Cell(g++, 1).SetValue("Thang điểm tối đa các câu thực hành trong đề:");
                    guide.Cell(g - 1, 1).Style.Font.Bold = true;
                    foreach (var q in distinctQuestions)
                    {
                        string maxText = q.Key.MaxScore.HasValue
                            ? q.Key.MaxScore.Value.ToString("0.###", CultureInfo.InvariantCulture) + " điểm"
                            : "Chưa xác định";
                        guide.Cell(g++, 1).SetValue($"   - Câu {q.Key.DisplayOrder} (Cau{q.Key.QuestionId}): tối đa {maxText}");
                    }
                }
                guide.Column(1).Width = 110;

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

        public static model_Result<List<PracticeGradeImportParsedRow>> ParseWorkbook(Stream stream)
        {
            const string unreadable = "Không đọc được tệp Excel. Vui lòng dùng tệp .xlsx hợp lệ.";
            if (stream == null || !stream.CanRead)
                return model_Result<List<PracticeGradeImportParsedRow>>.Fail("Vui lòng chọn tệp Excel (.xlsx).");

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
                    return model_Result<List<PracticeGradeImportParsedRow>>.Fail("Tệp Excel giải nén quá lớn. Vui lòng dùng tệp tải từ nút \"Tải tệp mẫu\".");
            }
            catch (Exception)
            {
                return model_Result<List<PracticeGradeImportParsedRow>>.Fail(unreadable);
            }
            stream.Position = 0;

            XLWorkbook wb;
            try
            {
                wb = new XLWorkbook(stream);
            }
            catch (Exception)
            {
                return model_Result<List<PracticeGradeImportParsedRow>>.Fail(unreadable);
            }

            using (wb)
            {
                var ws = wb.Worksheets.FirstOrDefault(s => string.Equals(s.Name, DataSheet, StringComparison.OrdinalIgnoreCase))
                    ?? wb.Worksheets.FirstOrDefault();
                if (ws == null)
                    return model_Result<List<PracticeGradeImportParsedRow>>.Fail("Tệp Excel không có sheet dữ liệu.");

                var lastRow = ws.LastRowUsed();
                if (lastRow == null || lastRow.RowNumber() < 2)
                    return model_Result<List<PracticeGradeImportParsedRow>>.Fail("Tệp Excel chưa có dòng dữ liệu nào.");

                int lastRowNumber = lastRow.RowNumber();
                var rows = new List<PracticeGradeImportParsedRow>();
                int gradedRowCount = 0;
                for (int r = 2; r <= lastRowNumber; r++)
                {
                    string rawExamId = ReadCellText(ws.Cell(r, 1));
                    string rawFileName = ReadCellText(ws.Cell(r, 2));
                    string feedback = ReadCellText(ws.Cell(r, 3));
                    string rawScore = ReadScoreCellText(ws.Cell(r, 4));

                    if (string.IsNullOrWhiteSpace(rawExamId) &&
                        string.IsNullOrWhiteSpace(rawFileName) &&
                        string.IsNullOrWhiteSpace(feedback) &&
                        string.IsNullOrWhiteSpace(rawScore))
                    {
                        continue;
                    }

                    if (rows.Count >= MaxWorksheetRows)
                        return model_Result<List<PracticeGradeImportParsedRow>>.Fail($"Tệp Excel vượt quá giới hạn tối đa {MaxWorksheetRows} dòng.");

                    if (!string.IsNullOrWhiteSpace(rawScore))
                    {
                        gradedRowCount++;
                        if (gradedRowCount > MaxRows)
                            return model_Result<List<PracticeGradeImportParsedRow>>.Fail($"Tệp Excel vượt quá giới hạn tối đa {MaxRows} dòng có điểm trong một lần nhập.");
                    }

                    var parsed = new PracticeGradeImportParsedRow
                    {
                        RowNumber = r,
                        RawExamId = rawExamId,
                        RawFileName = rawFileName,
                        Feedback = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim(),
                        RawScore = rawScore
                    };

                    if (int.TryParse(rawExamId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedExamId) && parsedExamId > 0)
                        parsed.ExamId = parsedExamId;

                    if (TryParseSubmissionFileName(rawFileName, out int attemptId, out string studentName, out int questionId))
                    {
                        parsed.AttemptId = attemptId;
                        parsed.StudentNameInFile = studentName;
                        parsed.QuestionId = questionId;
                    }

                    if (string.IsNullOrWhiteSpace(rawScore))
                    {
                        if (string.IsNullOrWhiteSpace(parsed.Feedback))
                        {
                            parsed.IsSkipped = true;
                        }
                        else
                        {
                            parsed.ParseError = "Có nhận xét nhưng chưa nhập điểm.";
                        }
                    }
                    else if (!ExamWorkflowService.TryParseGradeScore(rawScore, out decimal parsedScore))
                    {
                        parsed.ParseError = "Điểm không hợp lệ (chỉ nhập số, dùng dấu chấm hoặc phẩy).";
                    }
                    else
                    {
                        parsed.Score = parsedScore;
                    }

                    if (parsed.ParseError == null && !parsed.IsSkipped)
                    {
                        if (!parsed.ExamId.HasValue)
                            parsed.ParseError = "Cột ID (mã bài kiểm tra) không hợp lệ.";
                        else if (!parsed.AttemptId.HasValue || !parsed.QuestionId.HasValue)
                            parsed.ParseError = "Tên tệp bài làm không đúng định dạng [Thi #MaLuot]_HoTen_Cau{MaCau}.";
                        else if ((parsed.Feedback?.Length ?? 0) > MaxFeedbackLength)
                            parsed.ParseError = $"Nhận xét không vượt quá {MaxFeedbackLength} ký tự.";
                    }

                    rows.Add(parsed);
                }

                if (rows.Count == 0)
                    return model_Result<List<PracticeGradeImportParsedRow>>.Fail("Tệp Excel chưa có dòng dữ liệu nào.");

                return model_Result<List<PracticeGradeImportParsedRow>>.Success(rows);
            }
        }

        private static string ReadCellText(IXLCell cell)
        {
            if (cell == null || cell.IsEmpty()) return string.Empty;
            if (cell.DataType == XLDataType.Number)
                return cell.GetDouble().ToString("0.######", CultureInfo.InvariantCulture);
            return (cell.GetString() ?? string.Empty).Trim();
        }

        private static string ReadScoreCellText(IXLCell cell)
        {
            if (cell == null || cell.IsEmpty()) return string.Empty;
            if (cell.DataType == XLDataType.Number)
                return cell.GetDouble().ToString("0.######", CultureInfo.InvariantCulture);
            return (cell.GetString() ?? string.Empty).Trim();
        }

        private static void SetText(IXLCell cell, string value)
        {
            cell.Style.NumberFormat.Format = "@";
            cell.SetValue(value ?? string.Empty);
            cell.DataType = XLDataType.Text;
        }
    }

    public class ExamPracticeGradeImportService
    {
        private readonly ItExamDbContext _db;
        private readonly ExamWorkflowService _examService;

        public ExamPracticeGradeImportService(ItExamDbContext db, ExamWorkflowService examService)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _examService = examService ?? throw new ArgumentNullException(nameof(examService));
        }

        private IQueryable<TeacherClassAssignment> GradeAssignments(UserSessionModel teacher) =>
            AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(), teacher,
                new AccessScopeService(_db).GetEffectiveTeacherSubjectId(teacher), includeArchivedClasses: true);

        public async Task<model_Result<ExamResultsExportFile>> BuildTemplateAsync(
            int examId, int? classId, UserSessionModel currentUser)
        {
            if (!ExamWorkflowService.CanGradePractice(currentUser))
                return model_Result<ExamResultsExportFile>.Fail("Chỉ giáo viên phụ trách lớp và môn của bài kiểm tra mới được tải tệp mẫu chấm điểm.");

            if (classId.HasValue && classId.Value <= 0)
                return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền tải tệp mẫu cho lớp học này.");
            var assignments = GradeAssignments(currentUser);
            if (classId.HasValue)
                assignments = assignments.Where(a => a.ClassId == classId.Value);
            // Do not read an exam title or a class label before the exact school's active
            // subject/class assignment is authorized (including the existing archived policy).
            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Where(e => e.Id == examId && assignments.Any(a => a.SubjectId == e.SubjectId))
                .Select(e => new { e.Id, e.Title, e.SubjectId })
                .FirstOrDefaultAsync();
            if (exam == null)
                return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền tải tệp mẫu cho đề kiểm tra hoặc lớp học này.");

            string scopeLabel = "Tất cả lớp được phân công";
            var baseQuery = ExamWorkflowService.FinalizedResultAttempts(_db.ExamAttempts.AsNoTracking())
                .Where(a => a.ExamId == examId && !a.VoidedAtUtc.HasValue);

            if (classId.HasValue)
            {
                int targetClassId = classId.Value;
                var assignment = await assignments.Where(a => a.SubjectId == exam.SubjectId)
                    .Select(a => new { ClassName = a.SchoolClass.ClassName }).FirstOrDefaultAsync();
                if (assignment == null)
                    return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền tải tệp mẫu cho lớp học này.");
                if (!string.IsNullOrWhiteSpace(assignment.ClassName))
                    scopeLabel = "Lớp " + assignment.ClassName;
                baseQuery = baseQuery.Where(a => a.ClassId == targetClassId || (!a.ClassId.HasValue && a.Student.ClassId == targetClassId));
            }

            var scoped = await _examService.StaffReviewableAttemptsAsync(baseQuery, currentUser);
            if (scoped == null)
                return model_Result<ExamResultsExportFile>.Fail("Bạn không có quyền chấm điểm cho đề kiểm tra này.");

            var practiceAnswers = ExamPracticeRules.PracticeAnswers(_db.ExamAttemptAnswers);
            var attempts = await scoped
                .Where(a => practiceAnswers.Any(ans => ans.AttemptId == a.Id))
                .Select(a => new
                {
                    AttemptId = a.Id,
                    a.StudentId,
                    a.SubmitTime,
                    StudentName = a.Student == null ? "" : a.Student.FullName,
                    Username = a.Student == null ? "" : a.Student.Username,
                    ClassName = a.ClassId.HasValue
                        ? _db.Classes.Where(c => c.Id == a.ClassId.Value).Select(c => c.ClassName).FirstOrDefault()
                        : (a.Student == null || a.Student.SchoolClass == null ? "" : a.Student.SchoolClass.ClassName),
                    Answers = a.Answers
                        .OrderBy(ans => ans.Id)
                        .Select(ans => new
                        {
                            ans.Id,
                            ans.QuestionId,
                            ans.RequiresManualGrading,
                            ans.QuestionTypeAtStart,
                            QuestionType = ans.Question == null ? QuestionType.SingleChoice : ans.Question.QuestionType,
                            ans.MaxScoreAtStart,
                            ans.EarnedScore,
                            ans.ManualGradedAt,
                            ans.TeacherFeedback
                        }).ToList()
                })
                .ToListAsync();

            var latestPerStudent = attempts
                .GroupBy(a => a.StudentId)
                .Select(g => g.OrderByDescending(x => x.SubmitTime).ThenByDescending(x => x.AttemptId).First())
                .OrderBy(a => a.ClassName)
                .ThenBy(a => a.StudentName)
                .ThenBy(a => a.Username)
                .ToList();

            var templateRows = new List<PracticeGradeTemplateRow>();
            foreach (var attempt in latestPerStudent)
            {
                int displayOrder = 0;
                foreach (var ans in attempt.Answers)
                {
                    displayOrder++;
                    bool isPractice = ans.RequiresManualGrading ||
                        ans.QuestionTypeAtStart == QuestionType.CloudPractice ||
                        (!ans.QuestionTypeAtStart.HasValue && ans.QuestionType == QuestionType.CloudPractice);
                    if (!isPractice) continue;

                    templateRows.Add(new PracticeGradeTemplateRow
                    {
                        ExamId = exam.Id,
                        AttemptId = attempt.AttemptId,
                        QuestionId = ans.QuestionId,
                        DisplayOrder = displayOrder,
                        FileName = ExamPracticeGradeWorkbook.BuildSubmissionFileName(attempt.AttemptId, attempt.StudentName, ans.QuestionId),
                        StudentName = attempt.StudentName,
                        ClassName = attempt.ClassName,
                        MaxScore = ans.MaxScoreAtStart,
                        ExistingScore = ans.ManualGradedAt.HasValue ? (decimal?)ans.EarnedScore : null,
                        ExistingFeedback = ans.TeacherFeedback
                    });
                }
            }

            byte[] content = ExamPracticeGradeWorkbook.BuildTemplate(exam.Id, exam.Title, scopeLabel, templateRows);
            return model_Result<ExamResultsExportFile>.Success(new ExamResultsExportFile
            {
                Content = content,
                FileName = ExamPracticeGradeWorkbook.TemplateFileName(exam.Title, DateTime.Now)
            });
        }

        public async Task<model_Result<PracticeGradeImportPreviewResult>> PreviewImportAsync(
            int examId, Stream fileStream, UserSessionModel currentUser)
        {
            var evaluated = await EvaluateImportAsync(examId, fileStream, currentUser);
            if (!evaluated.IsSuccess)
                return model_Result<PracticeGradeImportPreviewResult>.Fail(evaluated.Message);

            return model_Result<PracticeGradeImportPreviewResult>.Success(evaluated.Data.Preview);
        }

        public async Task<model_Result<PracticeGradeImportCommitResult>> CommitImportAsync(
            int examId, Stream fileStream, UserSessionModel currentUser)
        {
            var evaluated = await EvaluateImportAsync(examId, fileStream, currentUser);
            if (!evaluated.IsSuccess)
                return model_Result<PracticeGradeImportCommitResult>.Fail(evaluated.Message);

            var validRows = evaluated.Data.Preview.Rows
                .Where(r => r.Status == "Valid" || r.Status == "Overwrite")
                .ToList();
            if (validRows.Count == 0)
                return model_Result<PracticeGradeImportCommitResult>.Fail("Không có dòng hợp lệ nào để lưu điểm.");

            var targetAttemptIds = validRows.Select(r => r.AttemptId.Value).Distinct().OrderBy(id => id).ToList();
            int applied = 0;
            int overwritten = 0;
            int runtimeErrors = 0;
            DateTime now = DateTime.Now;

            using (var transaction = _db.Database.BeginTransaction())
            {
                foreach (int attemptId in targetAttemptIds)
                {
                    await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                        .ToListAsync();
                }

                var scoped = await _examService.StaffReviewableAttemptsAsync(
                    _db.ExamAttempts.Where(a => targetAttemptIds.Contains(a.Id) && a.ExamId == examId), currentUser);
                var attemptsById = scoped == null
                    ? new Dictionary<int, ExamAttempt>()
                    : (await scoped.Include(a => a.Answers).ToListAsync()).ToDictionary(a => a.Id);

                var artifactsByKey = await LoadAuthorizedArtifactsAsync(attemptsById.Keys);

                foreach (var row in validRows)
                {
                    int attemptId = row.AttemptId.Value;
                    int questionId = row.QuestionId.Value;
                    if (!attemptsById.TryGetValue(attemptId, out var attempt) || !ExamWorkflowService.CanReviewAttempt(attempt.Status))
                    {
                        row.Status = "Error";
                        row.Message = "Không tìm thấy lượt thi đã nộp hoặc bạn không có quyền chấm.";
                        runtimeErrors++;
                        continue;
                    }

                    var answer = attempt.Answers.FirstOrDefault(a => a.QuestionId == questionId);
                    artifactsByKey.TryGetValue((attemptId, questionId), out var artifact);
                    bool wasGraded = answer != null && answer.ManualGradedAt.HasValue;

                    var input = new PracticeGradeInputModel
                    {
                        AttemptId = attemptId,
                        QuestionId = questionId,
                        Score = row.NewScore.Value,
                        TeacherFeedback = row.Feedback
                    };

                    string error = ExamWorkflowService.TryApplyPracticeGrade(attempt, answer, artifact, input, currentUser.UserId, now);
                    if (error != null)
                    {
                        row.Status = "Error";
                        row.Message = error;
                        runtimeErrors++;
                        continue;
                    }

                    applied++;
                    if (wasGraded) overwritten++;
                }

                await _db.SaveChangesAsync();
                transaction.Commit();
            }

            var preview = evaluated.Data.Preview;
            return model_Result<PracticeGradeImportCommitResult>.Success(new PracticeGradeImportCommitResult
            {
                ExamId = examId,
                AppliedCount = applied,
                OverwrittenCount = overwritten,
                SkippedCount = preview.SkippedCount,
                ErrorCount = preview.ErrorCount + runtimeErrors,
                Rows = preview.Rows
            }, $"Đã lưu điểm cho {applied} bài thực hành.");
        }

        private sealed class EvaluatedImport
        {
            public PracticeGradeImportPreviewResult Preview { get; set; }
        }

        private async Task<model_Result<EvaluatedImport>> EvaluateImportAsync(
            int examId, Stream fileStream, UserSessionModel currentUser)
        {
            if (!ExamWorkflowService.CanGradePractice(currentUser))
                return model_Result<EvaluatedImport>.Fail("Chỉ giáo viên phụ trách lớp và môn của bài kiểm tra mới được nhập điểm thực hành.");

            var assignments = GradeAssignments(currentUser);
            var exam = await AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), currentUser)
                .Where(e => e.Id == examId && assignments.Any(a => a.SubjectId == e.SubjectId))
                .Select(e => new { e.Id, e.Title })
                .FirstOrDefaultAsync();
            if (exam == null)
                return model_Result<EvaluatedImport>.Fail("Bạn không có quyền nhập điểm của đề kiểm tra này.");

            var parsedResult = ExamPracticeGradeWorkbook.ParseWorkbook(fileStream);
            if (!parsedResult.IsSuccess)
                return model_Result<EvaluatedImport>.Fail(parsedResult.Message);

            var parsedRows = parsedResult.Data;
            var candidateAttemptIds = parsedRows
                .Where(r => r.ExamId == examId && r.AttemptId.HasValue)
                .Select(r => r.AttemptId.Value)
                .Distinct()
                .ToList();

            var scopedQuery = candidateAttemptIds.Count == 0
                ? null
                : await _examService.StaffReviewableAttemptsAsync(
                    _db.ExamAttempts.AsNoTracking().Where(a => a.ExamId == examId && candidateAttemptIds.Contains(a.Id)), currentUser);

            var attemptsById = scopedQuery == null
                ? new Dictionary<int, LoadedAttempt>()
                : (await scopedQuery
                    .Select(a => new LoadedAttempt
                    {
                        AttemptId = a.Id,
                        ExamId = a.ExamId,
                        Status = a.Status,
                        VoidedAtUtc = a.VoidedAtUtc,
                        StudentName = a.Student == null ? "" : a.Student.FullName,
                        ClassName = a.ClassId.HasValue
                            ? _db.Classes.Where(c => c.Id == a.ClassId.Value).Select(c => c.ClassName).FirstOrDefault()
                            : (a.Student == null || a.Student.SchoolClass == null ? "" : a.Student.SchoolClass.ClassName),
                        Answers = a.Answers
                            .OrderBy(ans => ans.Id)
                            .Select(ans => new LoadedAnswer
                            {
                                Id = ans.Id,
                                QuestionId = ans.QuestionId,
                                RequiresManualGrading = ans.RequiresManualGrading,
                                MaxScoreAtStart = ans.MaxScoreAtStart,
                                EarnedScore = ans.EarnedScore,
                                ManualGradedAt = ans.ManualGradedAt
                            }).ToList()
                    })
                    .ToListAsync())
                    .ToDictionary(a => a.AttemptId);

            var artifactsByKey = await LoadAuthorizedArtifactsAsync(attemptsById.Keys);
            var previewRows = EvaluateParsedRows(exam.Id, parsedRows, attemptsById, artifactsByKey);

            var preview = new PracticeGradeImportPreviewResult
            {
                ExamId = exam.Id,
                ExamTitle = exam.Title,
                TotalRows = previewRows.Count,
                ValidCount = previewRows.Count(r => r.Status == "Valid" || r.Status == "Overwrite"),
                OverwriteCount = previewRows.Count(r => r.Status == "Overwrite"),
                SkippedCount = previewRows.Count(r => r.Status == "Skipped"),
                ErrorCount = previewRows.Count(r => r.Status == "Error"),
                Rows = previewRows
            };

            return model_Result<EvaluatedImport>.Success(new EvaluatedImport { Preview = preview });
        }

        // Candidate IDs originate in an untrusted workbook. Load file metadata only
        // after actual attempt authorization, and only when artifact owner matches it.
        private async Task<Dictionary<(int AttemptId, int QuestionId), ExamPracticeArtifactSummary>> LoadAuthorizedArtifactsAsync(
            IEnumerable<int> authorizedAttemptIds)
        {
            var ids = authorizedAttemptIds.Distinct().ToArray();
            var result = new Dictionary<(int, int), ExamPracticeArtifactSummary>();
            if (ids.Length == 0) return result;

            // Split batches to keep SQL parameter growth bounded for a large workbook.
            for (int offset = 0; offset < ids.Length; offset += 500)
            {
                var batch = ids.Skip(offset).Take(500).ToArray();
                var artifacts = _db.ExamPracticeArtifacts.AsNoTracking().Where(a => batch.Contains(a.AttemptId));
                var matching = await ExamWorkflowService.MatchingArtifactOwners(artifacts)
                    .Select(a => new LoadedArtifact
                    {
                        AttemptId = a.AttemptId,
                        Summary = new ExamPracticeArtifactSummary
                        {
                            QuestionId = a.QuestionId,
                            AppType = a.AppType,
                            CloudFileId = a.CloudFileId,
                            HasDriveFile = a.CloudFileId != null,
                            HasPrivateDriveFile = a.CloudFileId != null && a.PermissionId != null &&
                                a.PermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix),
                            HasContent = a.Content != null || a.DrawingFileId != null,
                            ContentType = a.ContentType,
                            CapturedAt = a.CapturedAt,
                            DriveLockedAt = a.DriveLockedAt,
                            DriveVerifiedAtUtc = a.DriveVerifiedAtUtc,
                            SubmittedViewerVerifiedAtUtc = a.SubmittedViewerVerifiedAtUtc,
                            SubmittedViewerError = a.SubmittedViewerError,
                            CaptureError = a.CaptureError == null || a.CaptureError == "" ? a.CaptureError :
                                (a.CaptureError.StartsWith("Tệp bị sửa lúc ") || a.CaptureError.StartsWith("Tệp có chỉnh sửa của "))
                                    ? SafeErrors.LateCaptureNotice : SafeErrors.CaptureFailureNotice
                        }
                    })
                    .ToListAsync();
                foreach (var row in matching)
                    result[(row.AttemptId, row.Summary.QuestionId)] = row.Summary;
                var mismatched = await ExamWorkflowService.MismatchedArtifactOwners(artifacts)
                    .Select(a => new { a.AttemptId, a.QuestionId }).ToListAsync();
                foreach (var row in mismatched)
                    result[(row.AttemptId, row.QuestionId)] = ExamWorkflowService.BlockedArtifactScope(row.QuestionId);
            }
            return result;
        }

        internal sealed class LoadedAttempt
        {
            public int AttemptId { get; set; }
            public int ExamId { get; set; }
            public ExamAttemptStatus Status { get; set; }
            public DateTime? VoidedAtUtc { get; set; }
            public string StudentName { get; set; }
            public string ClassName { get; set; }
            public List<LoadedAnswer> Answers { get; set; } = new List<LoadedAnswer>();
        }

        internal sealed class LoadedAnswer
        {
            public int Id { get; set; }
            public int QuestionId { get; set; }
            public bool RequiresManualGrading { get; set; }
            public decimal? MaxScoreAtStart { get; set; }
            public decimal EarnedScore { get; set; }
            public DateTime? ManualGradedAt { get; set; }
        }

        private sealed class LoadedArtifact
        {
            public int AttemptId { get; set; }
            public ExamPracticeArtifactSummary Summary { get; set; }
        }

        internal static List<PracticeGradeImportPreviewRow> EvaluateParsedRows(
            int expectedExamId,
            IEnumerable<PracticeGradeImportParsedRow> parsedRows,
            IDictionary<int, LoadedAttempt> attemptsById,
            IDictionary<(int AttemptId, int QuestionId), ExamPracticeArtifactSummary> artifactsByKey)
        {
            var result = new List<PracticeGradeImportPreviewRow>();
            var seenKeys = new HashSet<(int AttemptId, int QuestionId)>();

            foreach (var row in parsedRows)
            {
                var previewRow = new PracticeGradeImportPreviewRow
                {
                    RowNumber = row.RowNumber,
                    ExamId = row.ExamId,
                    AttemptId = row.AttemptId,
                    QuestionId = row.QuestionId,
                    FileName = row.RawFileName,
                    StudentName = row.StudentNameInFile,
                    NewScore = row.Score,
                    Feedback = row.Feedback
                };

                if (row.IsSkipped)
                {
                    previewRow.Status = "Skipped";
                    previewRow.Message = "Trống điểm (bỏ qua)";
                    if (row.ExamId == expectedExamId && row.AttemptId.HasValue &&
                        attemptsById.TryGetValue(row.AttemptId.Value, out var skipAttempt) && skipAttempt.ExamId == expectedExamId)
                    {
                        previewRow.StudentName = skipAttempt.StudentName;
                        previewRow.ClassName = skipAttempt.ClassName;
                    }
                    result.Add(previewRow);
                    continue;
                }

                if (row.ParseError != null)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = row.ParseError;
                    result.Add(previewRow);
                    continue;
                }

                if (row.ExamId.Value != expectedExamId)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = $"Mã đề trong tệp ({row.ExamId.Value}) không khớp đề đang chọn ({expectedExamId}).";
                    result.Add(previewRow);
                    continue;
                }

                var key = (row.AttemptId.Value, row.QuestionId.Value);
                if (!seenKeys.Add(key))
                {
                    previewRow.Status = "Error";
                    previewRow.Message = "Trùng bài làm (cùng lượt thi và mã câu) trong tệp Excel.";
                    result.Add(previewRow);
                    continue;
                }

                if (!attemptsById.TryGetValue(row.AttemptId.Value, out var attempt))
                {
                    previewRow.Status = "Error";
                    previewRow.Message = "Không tìm thấy lượt thi hoặc bạn không có quyền chấm bài của học sinh này.";
                    result.Add(previewRow);
                    continue;
                }

                previewRow.StudentName = attempt.StudentName;
                previewRow.ClassName = attempt.ClassName;

                if (attempt.ExamId != expectedExamId)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = "Lượt thi không thuộc đề kiểm tra đang chọn.";
                    result.Add(previewRow);
                    continue;
                }

                if (attempt.VoidedAtUtc.HasValue)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = "Lượt thi này đã hủy kết quả.";
                    result.Add(previewRow);
                    continue;
                }

                if (!ExamWorkflowService.CanReviewAttempt(attempt.Status))
                {
                    previewRow.Status = "Error";
                    previewRow.Message = "Lượt thi chưa nộp bài.";
                    result.Add(previewRow);
                    continue;
                }

                int displayOrder = 0;
                LoadedAnswer answer = null;
                foreach (var ans in attempt.Answers)
                {
                    displayOrder++;
                    if (ans.QuestionId == row.QuestionId.Value)
                    {
                        answer = ans;
                        previewRow.DisplayOrder = displayOrder;
                        break;
                    }
                }

                if (answer == null)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = $"Không tìm thấy câu Cau{row.QuestionId.Value} trong lượt thi #{row.AttemptId.Value}.";
                    result.Add(previewRow);
                    continue;
                }

                previewRow.MaxScore = answer.MaxScoreAtStart;
                previewRow.CurrentScore = answer.ManualGradedAt.HasValue ? (decimal?)answer.EarnedScore : null;

                artifactsByKey.TryGetValue(key, out var artifact);
                var stubAnswer = new ExamAttemptAnswer
                {
                    RequiresManualGrading = answer.RequiresManualGrading,
                    MaxScoreAtStart = answer.MaxScoreAtStart
                };
                string validationError = ExamPracticeRules.ValidatePracticeGrade(stubAnswer, artifact, row.Score.Value);
                if (validationError != null)
                {
                    previewRow.Status = "Error";
                    previewRow.Message = validationError;
                    result.Add(previewRow);
                    continue;
                }

                if (answer.ManualGradedAt.HasValue)
                {
                    previewRow.Status = "Overwrite";
                    previewRow.Message = $"Ghi đè điểm cũ ({answer.EarnedScore:0.###} → {row.Score.Value:0.###})";
                }
                else
                {
                    previewRow.Status = "Valid";
                    previewRow.Message = "Hợp lệ";
                }

                result.Add(previewRow);
            }

            return result;
        }
    }
}
