using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions;
using itexam_v2.Services.Questions.Strategies;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Exams
{
    public interface ITeacherExamManageService
    {
        Task<model_Result<QuestionBankPageViewModel>> GetQuestionBankAsync(QuestionFilterInputModel filter, UserSessionModel currentUser = null);
        Task<model_Result<int>> SaveQuestionAsync(QuestionUpsertViewModel model, Stream templateFile = null, string templateFileName = null);
        Task<model_Result<int>> SaveExamWithQuestionsAsync(ExamUpsertViewModel model);
        Task<model_Result<int>> CopyExamQuestionsAsync(int examId);
        Task<model_Result<int>> DeleteExamAsync(int examId);
        Task<model_Result<QuestionUpsertViewModel>> GetQuestionDetailAsync(int questionId, UserSessionModel currentUser = null);
        Task<model_Result<List<ExamManageListItemViewModel>>> GetTeacherExamsAsync(ExamFilterInputModel filter, UserSessionModel currentUser = null);
        Task<model_Result<ExamDetailForEditViewModel>> GetExamDetailForEditAsync(int examId, UserSessionModel currentUser = null);
        Task<model_Result<bool>> ToggleExamPublishStatusAsync(int examId);
        Task<model_Result<string>> UpdateExamAccessCodeAsync(int examId, string accessCode);
        Task<model_Result<List<ExamSchoolMappingRow>>> PreviewSchoolAssignmentAsync(string csv);
        Task<model_Result<int>> ApplySchoolAssignmentAsync(List<ExamSchoolMappingRow> reviewedRows);
    }

    public class TeacherExamManageService : ITeacherExamManageService
    {
        private const int SchoolAssignmentBatchLimit = 200;
        private const int QuestionBankPageSize = 20;
        private const int QuestionPreviewSourceLength = 2048;
        private const int QuestionSummaryLength = 180;
        private const string ExamDeletionNotAllowed = "Không tìm thấy kỳ kiểm tra hoặc bạn không có quyền xóa.";
        private const string LegacyAttemptTemplateChangeNotAllowed = "Có lượt thi cũ đang làm câu hỏi này. Vui lòng thay tệp mẫu sau khi lượt thi kết thúc.";

        private sealed class LegacyAttemptTemplateChangeException : Exception { }

        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IQuestionStrategyFactory _questionStrategyFactory;
        private readonly IAccessScopeService _accessScope;
        private readonly IExamPracticeService _practiceService;
        private readonly IPracticeFileStorage _practiceStorage;

        public TeacherExamManageService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IQuestionStrategyFactory questionStrategyFactory,
            IAccessScopeService accessScope = null,
            IExamPracticeService practiceService = null,
            IPracticeFileStorage practiceStorage = null)
        {
            _practiceService = practiceService;
            _practiceStorage = practiceStorage ?? new GoogleDriveStorageProvider();
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _questionStrategyFactory = questionStrategyFactory ?? throw new ArgumentNullException(nameof(questionStrategyFactory));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        public async Task<model_Result<List<ExamSchoolMappingRow>>> PreviewSchoolAssignmentAsync(string csv)
        {
            var session = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!session.IsSuccess || !AccessScopeService.IsSystemAdmin(session.Data))
                return model_Result<List<ExamSchoolMappingRow>>.Fail("Chỉ quản trị viên hệ thống được xem trước việc gán trường.");

            if (string.IsNullOrWhiteSpace(csv) || csv.Length > 200000)
                return model_Result<List<ExamSchoolMappingRow>>.Fail("Vui lòng nhập CSV không quá 200.000 ký tự.");

            var rows = ParseSchoolAssignments(csv);
            if (rows.Count == 0 || rows.Count > SchoolAssignmentBatchLimit)
                return model_Result<List<ExamSchoolMappingRow>>.Fail("Vui lòng gửi từ 1 đến 200 dòng dữ liệu mỗi đợt.");

            await EvaluateSchoolAssignmentsAsync(rows);
            return model_Result<List<ExamSchoolMappingRow>>.Success(rows);
        }

        public async Task<model_Result<int>> ApplySchoolAssignmentAsync(List<ExamSchoolMappingRow> reviewedRows)
        {
            var session = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!session.IsSuccess || !AccessScopeService.IsSystemAdmin(session.Data))
                return model_Result<int>.Fail("Chỉ quản trị viên hệ thống được gán trường cho đề kiểm tra.");

            var candidates = reviewedRows.Where(r => r.Status == "OK").OrderBy(r => r.ExamId).ToList();
            if (candidates.Count == 0)
                return model_Result<int>.Fail("Không có dòng OK để áp dụng.");

            var batchId = Guid.NewGuid();
            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var current = candidates.Select(r => new ExamSchoolMappingRow
                {
                    ExamId = r.ExamId,
                    SchoolId = r.SchoolId,
                    EvidenceNote = r.EvidenceNote
                }).ToList();
                await EvaluateSchoolAssignmentsAsync(current);
                if (current.Where((row, i) => !MatchesReviewedAssignment(candidates[i], row)).Any())
                    return model_Result<int>.Fail("Dữ liệu đã thay đổi. Chưa có đề nào được gán; hãy xem trước lại.");

                foreach (var row in current)
                {
                    int changed = await _db.Database.ExecuteSqlCommandAsync(
                        "UPDATE dbo.Exams SET SchoolId = @p0 WHERE Id = @p1 AND SchoolId IS NULL",
                        row.SchoolId, row.ExamId);
                    if (changed != 1)
                        return model_Result<int>.Fail("Đề đã thay đổi. Chưa có đề nào được gán; hãy xem trước lại.");
                }
                _db.ExamSchoolAssignments.AddRange(BuildAssignmentAudit(current, batchId, session.Data.UserId, DateTime.UtcNow));
                await _db.SaveChangesAsync();
                transaction.Commit();
            }

            return model_Result<int>.Success(candidates.Count, "Mã đợt gán: " + batchId);
        }

        internal static IEnumerable<ExamSchoolAssignment> BuildAssignmentAudit(
            IEnumerable<ExamSchoolMappingRow> applied, Guid batchId, int actorId, DateTime appliedAtUtc)
        {
            return applied.Select(row => new ExamSchoolAssignment
            {
                BatchId = batchId,
                AppliedByUserId = actorId,
                AppliedAtUtc = appliedAtUtc,
                ExamId = row.ExamId,
                OldSchoolId = null,
                NewSchoolId = row.SchoolId,
                EvidenceNote = row.EvidenceNote
            });
        }

        internal static bool MatchesReviewedAssignment(ExamSchoolMappingRow reviewed, ExamSchoolMappingRow current)
        {
            return current.Status == "OK" && current.CreatorSchoolId == reviewed.CreatorSchoolId &&
                current.OpenAttempts == reviewed.OpenAttempts &&
                current.UnknownSchoolAttempts == reviewed.UnknownSchoolAttempts &&
                current.AttemptSchoolIds.SequenceEqual(reviewed.AttemptSchoolIds);
        }

        internal static List<ExamSchoolMappingRow> ParseSchoolAssignments(string csv)
        {
            var rows = new List<ExamSchoolMappingRow>();
            using (var reader = new StringReader(csv.TrimStart('\uFEFF')))
            {
                int lineNumber = 1;
                bool firstRecord = true;
                while (reader.Peek() >= 0)
                {
                    int recordLine = lineNumber;
                    var fields = ReadMappingCsvRecord(reader, ref lineNumber);
                    if (fields.Count == 1 && string.IsNullOrWhiteSpace(fields[0])) continue;
                    bool header = firstRecord && fields.Count >= 2 &&
                        fields[0].Equals("examId", StringComparison.OrdinalIgnoreCase) &&
                        fields[1].Equals("schoolId", StringComparison.OrdinalIgnoreCase);
                    firstRecord = false;
                    if (header) continue;

                    var row = new ExamSchoolMappingRow { Line = recordLine };
                    int examId = 0, schoolId = 0;
                    if (fields.Count >= 2)
                    {
                        int.TryParse(fields[0], out examId);
                        int.TryParse(fields[1], out schoolId);
                    }
                    row.ExamId = examId;
                    row.SchoolId = schoolId;
                    row.EvidenceNote = fields.Count >= 3 ? fields[2] : null;
                    rows.Add(row);
                    if (rows.Count > SchoolAssignmentBatchLimit) break;
                }
            }
            return rows;
        }

        private static List<string> ReadMappingCsvRecord(StringReader reader, ref int lineNumber)
        {
            var fields = new List<string>();
            var field = new StringBuilder();
            bool quoted = false, closedQuote = false, malformed = false;
            while (true)
            {
                int next = reader.Read();
                if (next < 0)
                {
                    malformed |= quoted;
                    break;
                }
                char c = (char)next;
                if (c == '\r' || c == '\n')
                {
                    lineNumber++;
                    bool crlf = c == '\r' && reader.Peek() == '\n';
                    if (crlf) reader.Read();
                    if (!quoted) break;
                    field.Append(c);
                    if (crlf) field.Append('\n');
                }
                else if (quoted)
                {
                    if (c != '"') field.Append(c);
                    else if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                    {
                        quoted = false;
                        closedQuote = true;
                    }
                }
                else if (c == ',')
                {
                    fields.Add(closedQuote ? field.ToString() : field.ToString().Trim());
                    field.Clear();
                    closedQuote = false;
                }
                else if (c == '"' && !closedQuote && field.Length == 0)
                {
                    quoted = true;
                }
                else if (c == '"' || closedQuote)
                {
                    malformed = true;
                }
                else
                {
                    field.Append(c);
                }
            }
            if (malformed) return new List<string>();
            fields.Add(closedQuote ? field.ToString() : field.ToString().Trim());
            return fields;
        }

        private async Task EvaluateSchoolAssignmentsAsync(List<ExamSchoolMappingRow> rows)
        {
            var examIds = rows.Select(r => r.ExamId).Where(id => id > 0).Distinct().ToList();
            var schoolIds = rows.Select(r => r.SchoolId).Where(id => id > 0).Distinct().ToList();
            var examInfo = await _db.Exams.AsNoTracking().Where(e => examIds.Contains(e.Id))
                .Select(e => new { e.Id, e.SchoolId, CreatorSchoolId = e.CreatedByUser.SchoolId }).ToListAsync();
            var schools = await _db.Schools.AsNoTracking().Where(s => schoolIds.Contains(s.Id))
                .Select(s => s.Id).ToListAsync();
            var attemptInfo = await _db.ExamAttempts.AsNoTracking().Where(a => examIds.Contains(a.ExamId))
                .GroupBy(a => new { a.ExamId, a.Student.SchoolId })
                .Select(g => new
                {
                    g.Key.ExamId,
                    g.Key.SchoolId,
                    Total = g.Count(),
                    Open = g.Count(a => a.Status == ExamAttemptStatus.Doing)
                }).ToListAsync();
            var poolQuestions = _db.ExamQuestions.AsNoTracking().Where(q => examIds.Contains(q.ExamId))
                .Select(q => new { q.ExamId, q.QuestionId, q.Question.SchoolId });
            var answeredQuestions = _db.ExamAttemptAnswers.AsNoTracking()
                .Where(a => examIds.Contains(a.Attempt.ExamId))
                .Select(a => new { a.Attempt.ExamId, a.QuestionId, a.Question.SchoolId });
            var linkedQuestions = (await poolQuestions.Union(answeredQuestions).ToListAsync()).ToLookup(q => q.ExamId);

            var exams = examInfo.ToDictionary(e => e.Id);
            var attempts = attemptInfo.ToLookup(a => a.ExamId);
            var duplicates = new HashSet<int>(rows.GroupBy(r => r.ExamId).Where(g => g.Count() > 1).Select(g => g.Key));
            var existingSchools = new HashSet<int>(schools);
            foreach (var row in rows)
            {
                var groups = attempts[row.ExamId];
                var examExists = exams.TryGetValue(row.ExamId, out var exam);
                row.SchoolExists = existingSchools.Contains(row.SchoolId);
                row.ExamIsSchoolless = examExists && !exam.SchoolId.HasValue;
                row.CreatorSchoolId = exam?.CreatorSchoolId;
                row.AttemptSchoolIds = groups.Where(g => g.SchoolId.HasValue)
                    .Select(g => g.SchoolId.Value).OrderBy(id => id).ToList();
                row.UnknownSchoolAttempts = groups.Where(g => !g.SchoolId.HasValue).Sum(g => g.Total);
                row.OpenAttempts = groups.Sum(g => g.Open);
                row.IncompatibleQuestionIds = linkedQuestions[row.ExamId]
                    .Where(q => q.SchoolId != row.SchoolId)
                    .Select(q => q.QuestionId).Distinct().OrderBy(id => id).ToList();
                ClassifySchoolAssignment(row, examExists, duplicates.Contains(row.ExamId));
            }
        }

        internal static void ClassifySchoolAssignment(ExamSchoolMappingRow row, bool examExists, bool duplicate)
        {
            if (!examExists || !row.SchoolExists)
            {
                row.Status = "Invalid";
                row.Message = "Mã đề hoặc mã trường không hợp lệ.";
            }
            else if (duplicate || !row.ExamIsSchoolless)
            {
                row.Status = "Conflict";
                row.Message = duplicate ? "Mã đề xuất hiện nhiều lần." : "Đề đã được gán trường.";
            }
            else if (row.IncompatibleQuestionIds.Count > 0)
            {
                row.Status = "Conflict";
                row.Message = "Đề hoặc lượt làm bài có câu hỏi chưa gán trường hoặc thuộc trường khác.";
            }
            else if (string.IsNullOrWhiteSpace(row.EvidenceNote) || row.EvidenceNote.Length > 500)
            {
                row.Status = "Invalid";
                row.Message = "Cần ghi nguồn xác minh quyền sở hữu (tối đa 500 ký tự).";
            }
            else
            {
                row.Status = "OK";
                row.Message = "Chỉ áp dụng nếu đã xác minh quyền sở hữu.";
            }
        }

        public async Task<model_Result<QuestionBankPageViewModel>> GetQuestionBankAsync(
            QuestionFilterInputModel filter,
            UserSessionModel currentUser = null)
        {
            var query = FilterQuestionBank(ManagedQuestions(currentUser).AsNoTracking(), filter);
            int totalCount = await query.CountAsync();
            int totalPages = (int)Math.Ceiling((double)totalCount / QuestionBankPageSize);
            int page = Math.Max(1, Math.Min(filter?.Page ?? 1, totalPages));
            var items = await ProjectQuestionBank(SelectQuestionBankPage(query, page), currentUser).ToListAsync();

            foreach (var item in items)
            {
                item.QuestionTypeName = GetQuestionTypeFriendlyName(item.QuestionType);
                item.Summary = FormatQuestionSummary(item.Summary);
                item.ContentHtml = RichTextHtml.Sanitize(item.ContentHtml);
            }

            return model_Result<QuestionBankPageViewModel>.Success(new QuestionBankPageViewModel
            {
                Items = items,
                Page = page,
                TotalPages = totalPages,
                TotalCount = totalCount
            });
        }

        internal static IQueryable<Question> FilterQuestionBank(IQueryable<Question> query, QuestionFilterInputModel filter)
        {
            query = query.Where(q => q.IsActive);

            if (filter != null)
            {
                if (filter.ExamSchoolId.HasValue)
                    query = QuestionsForExamSchool(query, filter.ExamSchoolId);

                if (filter.SubjectId.HasValue)
                {
                    int subjectId = filter.SubjectId.Value;
                    query = query.Where(q => q.SubjectId == subjectId);
                }

                if (filter.Grade.HasValue)
                {
                    GradeLevel targetGrade = filter.Grade.Value;
                    query = query.Where(q => q.Grade == targetGrade);
                }

                if (filter.QuestionType.HasValue)
                {
                    QuestionType targetType = filter.QuestionType.Value;
                    query = query.Where(q => q.QuestionType == targetType);
                }

                if (filter.Difficulty.HasValue)
                {
                    QuestionDifficulty targetDiff = filter.Difficulty.Value;
                    query = query.Where(q => q.Difficulty == targetDiff);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(q => q.ContentHtml.Contains(kw));
                }
            }

            return query;
        }

        internal static IQueryable<Question> SelectQuestionBankPage(IQueryable<Question> query, int page)
        {
            return query.OrderByDescending(q => q.Id).Skip((page - 1) * QuestionBankPageSize).Take(QuestionBankPageSize);
        }

        internal static string FormatQuestionSummary(string htmlPrefix)
        {
            if (string.IsNullOrWhiteSpace(htmlPrefix)) return string.Empty;
            string text = WebUtility.HtmlDecode(Regex.Replace(htmlPrefix, "<[^>]*(?:>|$)", " "));
            text = Regex.Replace(text, "\\s+", " ").Trim();
            if (text.Length < QuestionSummaryLength && htmlPrefix.Length < QuestionPreviewSourceLength) return text;
            if (text.Length == 0) return string.Empty;
            int length = Math.Min(text.Length, QuestionSummaryLength - 1);
            if (char.IsHighSurrogate(text[length - 1])) length--;
            return text.Substring(0, length).TrimEnd() + "…";
        }

        internal static IQueryable<QuestionBankListItemViewModel> ProjectQuestionBank(IQueryable<Question> query, UserSessionModel currentUser)
        {
            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            int? schoolId = currentUser?.SchoolId;
            return query.Select(q => new QuestionBankListItemViewModel
            {
                Id = q.Id,
                SubjectId = q.SubjectId,
                Grade = q.Grade,
                QuestionType = q.QuestionType,
                Difficulty = q.Difficulty,
                ContentHtml = q.ContentHtml,
                Summary = q.ContentHtml == null ? null : q.ContentHtml.Substring(0,
                    q.ContentHtml.Length < QuestionPreviewSourceLength ? q.ContentHtml.Length : QuestionPreviewSourceLength),
                UsageCount = q.ExamQuestions.Count(eq =>
                    systemAdmin || (schoolId.HasValue && eq.Exam.SchoolId == schoolId))
            });
        }

        public async Task<model_Result<int>> SaveQuestionAsync(QuestionUpsertViewModel model, Stream templateFile = null, string templateFileName = null)
        {
            if (model == null)
            {
                return model_Result<int>.Fail("Dữ liệu câu hỏi không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Chỉ Giáo viên hoặc Quản trị viên mới có quyền thêm/sửa câu hỏi.");
            }

            if (model.QuestionType == QuestionType.Ordering && model.ScoringRule == QuestionScoringRule.PartialProgressive)
            {
                return model_Result<int>.Fail("Câu sắp xếp thứ tự chỉ hỗ trợ \"Đúng hết mới có điểm\" hoặc \"Chia đều từng vị trí\".");
            }

            if (!RichTextHtml.TrySanitize(model.ContentHtml, out string cleanContent) ||
                string.IsNullOrWhiteSpace(cleanContent) ||
                !RichTextHtml.TrySanitize(model.ExplanationHtml, out string cleanExplanation))
                return model_Result<int>.Fail("Nội dung HTML quá lớn hoặc không hợp lệ.");
            if (!QuestionJson.ValidAuthoringOptions(model.QuestionType, model.OptionsJson) ||
                (model.QuestionType == QuestionType.CloudPractice
                    ? !QuestionJson.ValidPracticeKey(model.AnswerKeyJson)
                    : !QuestionJson.ValidKey(model.AnswerKeyJson, model.QuestionType)))
                return model_Result<int>.Fail("Cấu trúc phương án hoặc đáp án đúng không hợp lệ.");

            IQuestionStrategy strategy = _questionStrategyFactory.GetStrategy(model.QuestionType);
            string optionsJson = OptionsForQuestionSave(model, templateFile != null);
            var payloadValidation = strategy.ValidatePayload(optionsJson, model.AnswerKeyJson);
            if (!payloadValidation.IsSuccess)
            {
                return model_Result<int>.Fail(payloadValidation.Message);
            }

            CloudPracticeOptionsPayload practiceOptions = ReadPracticeOptions(model.QuestionType, optionsJson);
            PracticeInstructionUpload template = null;
            if (templateFile != null)
            {
                if (practiceOptions == null)
                    return model_Result<int>.Fail("Chỉ câu hỏi thực hành Docs, Sheets hoặc Slides mới hỗ trợ tải tệp mẫu.");
                try { template = PracticeTemplateFiles.Read(practiceOptions.AppType, templateFileName, templateFile); }
                catch (InvalidDataException ex) { return model_Result<int>.Fail(ex.Message); }
            }

            Question entity;
            if (model.Id.HasValue && model.Id.Value > 0)
            {
                ExamWorkflowService workflow = null;
                bool queuedCapture = false;
                string previousTemplateId = null;
                using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
                {
                    entity = await ManagedQuestions(currentUser).FirstOrDefaultAsync(q => q.Id == model.Id.Value && q.IsActive);
                    if (entity == null)
                    {
                        return model_Result<int>.Fail("Không tìm thấy câu hỏi cần cập nhật.");
                    }

                    if (!_accessScope.CanModifyTeachingMaterial(currentUser, entity.SchoolId, entity.SubjectId))
                    {
                        return model_Result<int>.Fail("Bạn không có quyền chỉnh sửa câu hỏi thuộc trường hoặc môn học khác.");
                    }
                    if (template != null && !entity.SchoolId.HasValue)
                        return model_Result<int>.Fail("Chỉ tải tệp mẫu cho câu hỏi đã được gán trường.");

                    var oldPractice = ReadPracticeOptions(entity.QuestionType, entity.OptionsJson);
                    if (oldPractice != null && practiceOptions != null && oldPractice.AppType != practiceOptions.AppType &&
                        await _db.ExamQuestions.AnyAsync(eq => eq.QuestionId == entity.Id))
                        return model_Result<int>.Fail("Câu thực hành đã nằm trong đề kiểm tra, không thể đổi ứng dụng làm bài. Hãy tạo câu hỏi mới.");

                    string oldTemplateId = oldPractice?.TemplateFileId?.Trim();
                    bool changesTemplate = template != null || !string.Equals(oldTemplateId, practiceOptions?.TemplateFileId?.Trim(), StringComparison.Ordinal);
                    if (IsStaleTemplateEdit(model.TemplateRevision, oldTemplateId, entity.UploadedTemplateName, changesTemplate))
                        return model_Result<int>.Fail("Tệp mẫu đã được thay đổi. Vui lòng mở lại câu hỏi trước khi lưu.");
                    if (changesTemplate)
                        previousTemplateId = PracticeTemplateFiles.OwnedId(oldTemplateId, entity.UploadedTemplateName);
                    else if (entity.UploadedTemplateName != null && oldPractice?.AppType != practiceOptions?.AppType)
                        return model_Result<int>.Fail("Hãy gỡ hoặc thay tệp mẫu trước khi đổi ứng dụng thực hành.");

                    bool changesOrderingGrading = ChangesOrderingGradingDefinition(entity, model);
                    if (changesOrderingGrading)
                    {
                        workflow = new ExamWorkflowService(_db, _authVerificationService, _questionStrategyFactory, _accessScope, _practiceService);
                        try { queuedCapture = await workflow.FinalizeAbandonedAttemptsAsync(entity.Id, DateTime.Now); }
                        catch (ExamWorkflowService.InvalidQuestionGradeException ex)
                        {
                            return model_Result<int>.Fail(ex.Message);
                        }
                    }

                    if (changesOrderingGrading &&
                        await _db.ExamAttemptAnswers.AnyAsync(a => a.QuestionId == entity.Id &&
                            a.Attempt.Status == ExamAttemptStatus.Doing))
                    {
                        return model_Result<int>.Fail("Đang có lượt làm bài chưa chấm với câu sắp xếp thứ tự này. " +
                            "Chỉ được sửa nội dung câu dẫn, giải thích, khối lớp hoặc mức độ cho đến khi các lượt đó nộp bài.");
                    }

                    if (entity.QuestionType != model.QuestionType)
                    {
                        var oldType = entity.QuestionType;
                        int questionId = entity.Id;
                        bool usedInPracticeExam = await _db.ExamQuestions.AnyAsync(eq => eq.QuestionId == questionId &&
                            eq.Exam.ExamQuestions.Any(item => item.Question.QuestionType == QuestionType.CloudPractice));
                        if (usedInPracticeExam || ((ExamPracticeRules.IsPractice(oldType) || ExamPracticeRules.IsPractice(model.QuestionType)) &&
                            await _db.ExamQuestions.AnyAsync(eq => eq.QuestionId == questionId)))
                            return model_Result<int>.Fail("Câu hỏi đã nằm trong đề có bài thực hành, không thể đổi loại câu hỏi vì sẽ lệch cơ cấu 7/3 điểm.");
                        var matrixPools = await _db.ExamQuestions
                            .Where(eq => eq.QuestionId == entity.Id && eq.Exam.QuestionMatrixJson != null)
                            .Select(eq => new
                            {
                                eq.Exam.QuestionMatrixJson,
                                Available = eq.Exam.ExamQuestions.Count(item => item.Question.IsActive &&
                                    item.Question.QuestionType == oldType)
                            }).ToListAsync();
                        if (matrixPools.Any(pool => ExamQuestionMatrix.LosingQuestionBreaksQuota(
                            pool.QuestionMatrixJson, oldType, pool.Available)))
                            return model_Result<int>.Fail("Đổi loại câu hỏi sẽ làm thiếu câu trong ma trận. Hãy cập nhật ma trận của đề trước.");
                    }

                    entity.Grade = model.Grade;
                    entity.QuestionType = model.QuestionType;
                    entity.Difficulty = model.Difficulty;
                    entity.ScoringRule = model.ScoringRule;
                    entity.ContentHtml = cleanContent.Trim();
                    entity.OptionsJson = optionsJson.Trim();
                    entity.AnswerKeyJson = model.AnswerKeyJson.Trim();
                    entity.ExplanationHtml = string.IsNullOrWhiteSpace(cleanExplanation) ? null : cleanExplanation.Trim();
                    entity.UpdatedAt = DateTime.Now;
                    if (changesTemplate) entity.UploadedTemplateName = null;

                    async Task SaveEditAsync()
                    {
                        await _db.SaveChangesAsync();
                        DateTime now = DateTime.Now;
                        if (changesTemplate && oldPractice != null && await _db.ExamAttemptAnswers.AnyAsync(a => a.QuestionId == entity.Id &&
                            !a.QuestionTypeAtStart.HasValue && a.Attempt.Status == ExamAttemptStatus.Doing && a.Attempt.ExpiresAt > now))
                            throw new LegacyAttemptTemplateChangeException();
                        transaction.Commit();
                    }

                    try
                    {
                        if (template != null)
                            await SaveUploadedQuestionTemplateAsync(entity, practiceOptions, template, SaveEditAsync);
                        else
                            await SaveEditAsync();
                    }
                    catch (LegacyAttemptTemplateChangeException)
                    {
                        return model_Result<int>.Fail(LegacyAttemptTemplateChangeNotAllowed);
                    }
                    catch (Exception ex) when (template != null && PracticeWorkspaceService.IsInstructionStorageError(ex))
                    {
                        return PracticeWorkspaceService.TemplateStorageFailure(ex);
                    }
                }

                await PracticeTemplateFiles.DeleteUnreferencedAsync(_db, previousTemplateId, _practiceStorage.DeletePrivateItemAsync);
                if (queuedCapture)
                    ExamPracticeCaptureWorker.Wake();
                return model_Result<int>.Success(entity.Id, "Lưu câu hỏi vào ngân hàng thành công!");
            }
            else
            {
                var schoolId = GetAuthoredSchoolId(currentUser, model.SchoolId);
                if (!schoolId.HasValue || !await _db.Schools.AnyAsync(s => s.Id == schoolId && s.IsActive))
                    return model_Result<int>.Fail("Vui lòng chọn một trường đang hoạt động cho câu hỏi.");

                int subjectId = model.SubjectId ?? _accessScope.GetEffectiveTeacherSubjectId(currentUser);
                if (!_accessScope.CanModifyTeachingMaterial(currentUser, schoolId, subjectId))
                    return model_Result<int>.Fail("Bạn không có quyền tạo câu hỏi cho môn học này.");

                entity = new Question
                {
                    Grade = model.Grade,
                    QuestionType = model.QuestionType,
                    Difficulty = model.Difficulty,
                    ScoringRule = model.ScoringRule,
                    ContentHtml = cleanContent.Trim(),
                    OptionsJson = optionsJson.Trim(),
                    AnswerKeyJson = model.AnswerKeyJson.Trim(),
                    ExplanationHtml = string.IsNullOrWhiteSpace(cleanExplanation) ? null : cleanExplanation.Trim(),
                    IsActive = true,
                    SchoolId = schoolId,
                    SubjectId = subjectId,
                    CreatedByUserId = currentUser.UserId,
                    CreatedAt = DateTime.Now
                };
                _db.Questions.Add(entity);
                if (template != null)
                {
                    using (var transaction = _db.Database.BeginTransaction())
                    {
                        await _db.SaveChangesAsync();
                        try
                        {
                            await SaveUploadedQuestionTemplateAsync(entity, practiceOptions, template, async () =>
                            {
                                await _db.SaveChangesAsync();
                                transaction.Commit();
                            });
                        }
                        catch (Exception ex) when (PracticeWorkspaceService.IsInstructionStorageError(ex))
                        { return PracticeWorkspaceService.TemplateStorageFailure(ex); }
                    }
                    return model_Result<int>.Success(entity.Id, "Lưu câu hỏi vào ngân hàng thành công!");
                }
            }

            await _db.SaveChangesAsync();
            return model_Result<int>.Success(entity.Id, "Lưu câu hỏi vào ngân hàng thành công!");
        }

        private static CloudPracticeOptionsPayload ReadPracticeOptions(QuestionType type, string optionsJson) =>
            ExamPracticeRules.IsPractice(type) && CloudPracticeQuestionHelper.TryReadOptions(optionsJson, out var options) ? options : null;

        internal static string OptionsForQuestionSave(QuestionUpsertViewModel model, bool hasTemplateUpload)
        {
            var options = hasTemplateUpload ? ReadPracticeOptions(model.QuestionType, model.OptionsJson) : null;
            if (options == null)
                return model.OptionsJson;

            options.TemplateFileId = null;
            return JsonConvert.SerializeObject(options);
        }

        private static string TemplateRevision(string templateId) => "id:" + (templateId?.Trim() ?? string.Empty);

        internal static bool IsStaleTemplateEdit(string revision, string currentTemplateId, string uploadedName, bool changesTemplate) =>
            string.IsNullOrEmpty(revision)
                ? changesTemplate && PracticeTemplateFiles.OwnedId(currentTemplateId, uploadedName) != null
                : !string.Equals(revision, TemplateRevision(currentTemplateId), StringComparison.Ordinal);

        private async Task SaveUploadedQuestionTemplateAsync(Question question, CloudPracticeOptionsPayload options,
            PracticeInstructionUpload template, Func<Task> save)
        {
            int schoolId = question.SchoolId.Value;
            string code = await _db.Schools.AsNoTracking().Where(s => s.Id == schoolId).Select(s => s.SchoolCode).FirstOrDefaultAsync();
            string folderId = await new PracticeFolderResolver(new SqlPracticeFolderStore(), _practiceStorage)
                .ResolveAsync(PracticeFolderPaths.ForTemplate(schoolId, code));

            await PracticeInstructionFileChanges.ReplaceAsync(null,
                () => PracticeTemplateFiles.SaveAsync(_practiceStorage as IPracticeTemplateStorage, folderId, $"[q{question.Id}] ", template),
                async fileId =>
                {
                    options.TemplateFileId = fileId;
                    question.OptionsJson = JsonConvert.SerializeObject(options);
                    question.UploadedTemplateName = template.FileName;
                    await save();
                }, _practiceStorage.DeletePrivateItemAsync);
        }

        /// <summary>
        /// Câu sắp xếp: thay đổi loại, quy tắc điểm, các bước (id/nội dung) hoặc đáp án sẽ làm lượt đang làm bị chấm theo đề khác.
        /// </summary>
        public static bool ChangesOrderingGradingDefinition(Question existing, QuestionUpsertViewModel model)
        {
            if (existing.QuestionType != QuestionType.Ordering && model.QuestionType != QuestionType.Ordering)
                return false;

            return existing.QuestionType != model.QuestionType ||
                existing.ScoringRule != model.ScoringRule ||
                !SameJson(existing.OptionsJson, model.OptionsJson) ||
                !SameJson(existing.AnswerKeyJson, model.AnswerKeyJson);
        }

        private static JToken ParseJsonVerbatim(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json ?? "null")) { DateParseHandling = DateParseHandling.None })
            {
                return JToken.ReadFrom(reader);
            }
        }

        private static bool SameJson(string left, string right)
        {
            try
            {
                return JToken.DeepEquals(ParseJsonVerbatim(left), ParseJsonVerbatim(right));
            }
            catch (JsonException)
            {
                return string.Equals(left?.Trim(), right?.Trim(), StringComparison.Ordinal);
            }
        }

        public async Task<model_Result<int>> SaveExamWithQuestionsAsync(ExamUpsertViewModel model)
        {
            if (model == null || model.SelectedQuestions == null || !model.SelectedQuestions.Any())
            {
                return model_Result<int>.Fail("Vui lòng chọn ít nhất một câu hỏi từ ngân hàng để đưa vào đề kiểm tra.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền tạo hoặc chỉnh sửa đề kiểm tra.");
            }

            Exam examEntity = null;
            int? targetSchoolId;
            if (model.Id.GetValueOrDefault() > 0)
            {
                examEntity = await ManagedExams(currentUser).Include(e => e.ExamQuestions.Select(eq => eq.Question))
                    .FirstOrDefaultAsync(e => e.Id == model.Id.Value);
                if (!CanEditExam(examEntity, currentUser, _accessScope))
                {
                    return model_Result<int>.Fail("Không tìm thấy đề kiểm tra hoặc bạn không có quyền chỉnh sửa.");
                }

                if (!CanReplaceExamPool(currentUser, examEntity.ExamQuestions))
                {
                    return model_Result<int>.Fail("Không thể lưu đề có câu hỏi ngoài phạm vi của bạn. Vui lòng liên hệ quản trị viên hệ thống.");
                }
                targetSchoolId = examEntity.SchoolId;
            }
            else
            {
                targetSchoolId = GetAuthoredSchoolId(currentUser, model.SchoolId);
                if (!await IsActiveExamSchoolAsync(targetSchoolId))
                {
                    return model_Result<int>.Fail("Vui lòng chọn một trường đang hoạt động cho đề kiểm tra.");
                }
            }

            int targetSubjectId = examEntity?.SubjectId ?? model.SubjectId ?? _accessScope.GetEffectiveTeacherSubjectId(currentUser);
            if (!_accessScope.CanModifyTeachingMaterial(currentUser, targetSchoolId, targetSubjectId))
                return model_Result<int>.Fail("Bạn không có quyền lưu đề kiểm tra cho môn học này.");

            var distinctPicked = model.SelectedQuestions
                .GroupBy(x => x.QuestionId)
                .Select(g => g.First())
                .ToList();

            if (distinctPicked.Any(item => !ExamQuestionPickItem.IsValidScore(item.Score)))
                return model_Result<int>.Fail(ExamQuestionPickItem.InvalidScoreMessage);

            var pickedIds = distinctPicked.Select(x => x.QuestionId).ToList();
            var existingLinks = examEntity?.ExamQuestions.ToDictionary(q => q.QuestionId) ??
                new Dictionary<int, ExamQuestion>();
            var newIds = NewExamQuestionIds(pickedIds, existingLinks.Keys);

            if (!ExamQuestionMatrix.TryParse(model.QuestionMatrixJson, out var matrix))
                return model_Result<int>.Fail("Ma trận phải có ít nhất một câu hỏi và số câu của mỗi loại phải là số nguyên không âm.");

            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                try
                {
                    var validQuestionQuery = QuestionsForExamSchool(_db.Questions.AsNoTracking(), targetSchoolId)
                        .Where(q => newIds.Contains(q.Id) && q.IsActive);
                    validQuestionQuery = validQuestionQuery.Where(q => q.SubjectId == targetSubjectId);

                    var validQuestions = await validQuestionQuery.Select(q => new { q.Id, q.QuestionType }).ToListAsync();
                    var invalidIds = newIds.Except(validQuestions.Select(q => q.Id)).ToList();
                    if (invalidIds.Count > 0)
                    {
                        return model_Result<int>.Fail("Các câu hỏi sau không khả dụng hoặc ngoài phạm vi trường/môn học: #" +
                            string.Join(", #", invalidIds) + ".");
                    }

                    var pickedTypes = await _db.Questions.AsNoTracking().Where(q => pickedIds.Contains(q.Id))
                        .Select(q => new { q.Id, q.QuestionType }).ToDictionaryAsync(q => q.Id, q => q.QuestionType);
                    string scoreError = ExamPracticeRules.ValidateMixedScore(distinctPicked
                        .Where(item => pickedTypes.ContainsKey(item.QuestionId))
                        .Select(item => (pickedTypes[item.QuestionId], item.Score)), matrix);
                    if (scoreError != null)
                        return model_Result<int>.Fail(scoreError);

                    string normalizedMatrix = null;
                    if (matrix != null)
                    {
                        var retainedIds = pickedIds.Intersect(existingLinks.Keys).ToList();
                        var retainedTypes = await ActiveQuestionTypes(_db.Questions.AsNoTracking(), retainedIds).ToListAsync();
                        var pool = validQuestions.Select(q => q.QuestionType).Concat(retainedTypes).ToLookup(type => type);
                        foreach (var entry in matrix)
                        {
                            int available = pool[entry.Key].Count();
                            if (entry.Value > available)
                                return model_Result<int>.Fail($"Loại \"{GetQuestionTypeFriendlyName(entry.Key)}\" chỉ có {available} câu trong kho đề.");
                        }
                        normalizedMatrix = ExamQuestionMatrix.Serialize(matrix);
                    }

                    if (examEntity != null)
                    {
                        var currentSchool = await _db.Database.SqlQuery<int?>(
                            "SELECT SchoolId FROM dbo.Exams WITH (UPDLOCK) WHERE Id = @p0", examEntity.Id).ToListAsync();
                        if (currentSchool.Count != 1 || currentSchool[0] != targetSchoolId)
                            return model_Result<int>.Fail("Trường của đề đã thay đổi. Vui lòng tải lại đề trước khi lưu.");

                        var currentIds = await _db.ExamQuestions.AsNoTracking().Where(q => q.ExamId == examEntity.Id)
                            .Select(q => q.QuestionId).ToListAsync();
                        if (!new HashSet<int>(currentIds).SetEquals(existingLinks.Keys))
                            return model_Result<int>.Fail("Kho câu hỏi của đề đã thay đổi. Vui lòng tải lại đề trước khi lưu.");

                        examEntity.AccessCode = string.IsNullOrWhiteSpace(model.AccessCode) ? null : model.AccessCode.Trim();
                        examEntity.QuestionMatrixJson = normalizedMatrix;
                        examEntity.Grade = model.Grade;
                        examEntity.Title = model.Title.Trim();
                        examEntity.Description = model.Description?.Trim();
                        examEntity.DurationMinutes = model.DurationMinutes;
                        examEntity.MaxAttempts = model.MaxAttempts;
                        examEntity.ShuffleQuestions = model.ShuffleQuestions;
                        examEntity.ShuffleOptions = model.ShuffleOptions;
                        examEntity.EnableFocusMonitoring = model.EnableFocusMonitoring;
                        examEntity.AllowStudentViewResult = model.AllowStudentViewResult;
                        examEntity.IsPublished = model.IsPublished;

                        var retainedIds = new HashSet<int>(pickedIds);
                        _db.ExamQuestions.RemoveRange(existingLinks.Values.Where(q => !retainedIds.Contains(q.QuestionId)));
                    }
                    else
                    {
                        examEntity = new Exam
                        {
                            AccessCode = string.IsNullOrWhiteSpace(model.AccessCode) ? null : model.AccessCode.Trim(),
                            QuestionMatrixJson = normalizedMatrix,
                            Grade = model.Grade,
                            Title = model.Title.Trim(),
                            Description = model.Description?.Trim(),
                            DurationMinutes = model.DurationMinutes,
                            MaxAttempts = model.MaxAttempts,
                            ShuffleQuestions = model.ShuffleQuestions,
                            ShuffleOptions = model.ShuffleOptions,
                            EnableFocusMonitoring = model.EnableFocusMonitoring,
                            AllowStudentViewResult = model.AllowStudentViewResult,
                            IsPublished = model.IsPublished,
                            SchoolId = targetSchoolId,
                            SubjectId = targetSubjectId,
                            CreatedByUserId = currentUser.UserId,
                            CreatedAt = DateTime.Now
                        };
                        _db.Exams.Add(examEntity);
                        await _db.SaveChangesAsync();
                    }

                    int orderIdx = 1;
                    foreach (var item in distinctPicked)
                    {
                        if (!existingLinks.TryGetValue(item.QuestionId, out var link))
                        {
                            link = new ExamQuestion { ExamId = examEntity.Id, QuestionId = item.QuestionId };
                            _db.ExamQuestions.Add(link);
                        }
                        link.Score = item.Score;
                        link.OrderIndex = item.OrderIndex > 0 ? item.OrderIndex : orderIdx++;
                    }

                    await _db.SaveChangesAsync();
                    transaction.Commit();

                    return model_Result<int>.Success(examEntity.Id, "Lưu đề kiểm tra thành công!");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<int>.Fail(SafeErrors.PublicMessage(ex, "TeacherExam.Save", "Chưa thể lưu đề kiểm tra. Vui lòng thử lại."));
                }
            }
        }

        public async Task<model_Result<int>> CopyExamQuestionsAsync(int examId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            const string notAllowed = "Không tìm thấy đề kiểm tra hoặc bạn không có quyền sao chép.";
            if (currentUser?.IsTeacher != true)
            {
                return model_Result<int>.Fail(notAllowed);
            }

            var source = await ManagedExams(currentUser)
                .Include(e => e.ExamQuestions)
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == examId);
            if (!CanEditExam(source, currentUser, _accessScope))
            {
                return model_Result<int>.Fail(notAllowed);
            }

            if (!await IsActiveExamSchoolAsync(source.SchoolId))
            {
                return model_Result<int>.Fail("Vui lòng chọn một trường đang hoạt động cho đề kiểm tra.");
            }

            var copy = CreateExamQuestionCopy(source, currentUser.UserId);
            _db.Exams.Add(copy);
            await _db.SaveChangesAsync();
            return model_Result<int>.Success(copy.Id, "Đã sao chép câu hỏi sang đề kiểm tra mới.");
        }

        public async Task<model_Result<int>> DeleteExamAsync(int examId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (currentUser?.IsTeacher != true)
            {
                return model_Result<int>.Fail(ExamDeletionNotAllowed);
            }

            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var exam = await ManagedExams(currentUser).SingleOrDefaultAsync(e => e.Id == examId);
                var failure = await GetExamDeletionFailureAsync(exam, currentUser, _accessScope,
                    () => _db.ExamAttempts.AnyAsync(a => a.ExamId == examId));
                if (failure != null)
                {
                    return failure;
                }

                var reports = await _db.QuestionIssueReports.Where(r => r.ExamId == examId).ToListAsync();
                foreach (var report in reports)
                {
                    report.ExamId = null;
                }

                _db.Exams.Remove(exam);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }

            return model_Result<int>.Success(examId, "Đã xóa kỳ kiểm tra.");
        }

        internal static async Task<model_Result<int>> GetExamDeletionFailureAsync(Exam exam, UserSessionModel user,
            IAccessScopeService accessScope, Func<Task<bool>> hasAttempts)
        {
            if (!CanEditExam(exam, user, accessScope))
            {
                return model_Result<int>.Fail(ExamDeletionNotAllowed);
            }

            return await hasAttempts()
                ? model_Result<int>.Fail("Không thể xóa kỳ kiểm tra vì đã có lượt làm bài của học sinh.")
                : null;
        }

        private Task<bool> IsActiveExamSchoolAsync(int? schoolId)
        {
            return schoolId.HasValue ? ActiveExamSchool(_db.Schools, schoolId).AnyAsync() : Task.FromResult(false);
        }

        internal static IQueryable<School> ActiveExamSchool(IQueryable<School> schools, int? schoolId)
        {
            return schools.Where(s => s.Id == schoolId && s.IsActive);
        }

        internal static bool CanEditExam(Exam exam, UserSessionModel user, IAccessScopeService accessScope)
        {
            return exam != null && AccessScopeService.CanAccessExamSchool(user, exam.SchoolId) &&
                accessScope.CanModifyTeachingMaterial(user, exam.SchoolId, exam.SubjectId);
        }

        internal static Exam CreateExamQuestionCopy(Exam source, int teacherId)
        {
            const string copySuffix = " (bản sao)";
            const int maxTitleLength = 300;
            int titleLength = Math.Min(source.Title.Length, maxTitleLength - copySuffix.Length);
            if (titleLength > 0 && char.IsHighSurrogate(source.Title[titleLength - 1]))
                titleLength--;

            return new Exam
            {
                Title = source.Title.Substring(0, titleLength).TrimEnd() + copySuffix,
                Grade = source.Grade,
                SchoolId = source.SchoolId,
                SubjectId = source.SubjectId,
                CreatedByUserId = teacherId,
                QuestionMatrixJson = source.QuestionMatrixJson,
                ShuffleQuestions = source.ShuffleQuestions,
                ShuffleOptions = source.ShuffleOptions,
                AllowStudentViewResult = source.AllowStudentViewResult,
                ExamQuestions = source.ExamQuestions.Select(link => new ExamQuestion
                {
                    QuestionId = link.QuestionId,
                    Score = link.Score,
                    OrderIndex = link.OrderIndex
                }).ToList()
            };
        }

        internal static List<int> NewExamQuestionIds(IEnumerable<int> pickedIds, IEnumerable<int> savedIds)
        {
            return pickedIds.Except(savedIds).ToList();
        }

        internal static IQueryable<QuestionType> ActiveQuestionTypes(IQueryable<Question> questions, List<int> ids)
        {
            return questions.Where(q => ids.Contains(q.Id) && q.IsActive).Select(q => q.QuestionType);
        }

        internal static bool CanReplaceExamPool(UserSessionModel currentUser, IEnumerable<ExamQuestion> examQuestions)
        {
            return !AccessScopeService.GetSchoolAdminId(currentUser).HasValue ||
                examQuestions.All(eq => eq.Question != null && AccessScopeService.CanSchoolAdminReadMaterial(currentUser, eq.Question.SchoolId));
        }

        internal static int? GetAuthoredSchoolId(UserSessionModel user, int? requestedSchoolId)
        {
            return AccessScopeService.IsSystemAdmin(user) ? requestedSchoolId : user.SchoolId;
        }

        internal static IQueryable<Question> QuestionsForExamSchool(IQueryable<Question> questions, int? schoolId)
        {
            if (!schoolId.HasValue)
                return questions.Where(q => false);
            return questions.Where(q => q.SchoolId == schoolId);
        }

        private IQueryable<Question> ManagedQuestions(UserSessionModel user)
        {
            var questions = QuestionsInBankScope(_db.Questions, user);
            if (user != null && user.IsTeacher)
            {
                var subjectIds = _accessScope.GetTeachingSubjectIds(user);
                return questions.Where(q => subjectIds.Contains(q.SubjectId));
            }
            return questions;
        }

        internal static IQueryable<Question> QuestionsInBankScope(IQueryable<Question> questions, UserSessionModel user)
        {
            return AccessScopeService.IsSystemAdmin(user) ? questions : QuestionsForExamSchool(questions, user?.SchoolId);
        }

        private IQueryable<Exam> ManagedExams(UserSessionModel user)
        {
            var exams = AccessScopeService.ExamsInScope(_db.Exams, user);
            if (user != null && user.IsTeacher)
            {
                var subjectIds = _accessScope.GetTeachingSubjectIds(user);
                exams = exams.Where(e => subjectIds.Contains(e.SubjectId));
            }
            return exams;
        }

        public async Task<model_Result<List<ExamManageListItemViewModel>>> GetTeacherExamsAsync(
            ExamFilterInputModel filter,
            UserSessionModel currentUser = null)
        {
            IQueryable<Exam> query = ManagedExams(currentUser).AsNoTracking();

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            bool systemAdmin = AccessScopeService.IsSystemAdmin(currentUser);
            int? schoolId = currentUser?.SchoolId;
            if (filter != null)
            {
                if (filter.Grade.HasValue)
                {
                    GradeLevel targetGrade = filter.Grade.Value;
                    query = query.Where(e => e.Grade == targetGrade);
                }

                if (filter.IsPublished.HasValue)
                {
                    bool status = filter.IsPublished.Value;
                    query = query.Where(e => e.IsPublished == status);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(e => e.Title.Contains(kw) || (e.AccessCode != null && e.AccessCode.Contains(kw)));
                }
            }

            var rawExams = await query
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new
                {
                    e.Id,
                    e.Grade,
                    e.Title,
                    e.Description,
                    e.AccessCode,
                    e.QuestionMatrixJson,
                    e.DurationMinutes,
                    e.MaxAttempts,
                    e.IsPublished,
                    QuestionCount = e.ExamQuestions.Count(eq => !adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId),
                    ActiveTypes = e.ExamQuestions.Where(eq => e.QuestionMatrixJson != null && eq.Question.IsActive &&
                            (!adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId))
                        .Select(eq => eq.Question.QuestionType),
                    TotalScore = e.ExamQuestions
                        .Where(eq => !adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId)
                        .Select(eq => (decimal?)eq.Score).Sum() ?? 0m,
                    AttemptCount = e.ExamAttempts.Count(a => systemAdmin || a.Student.SchoolId == schoolId),
                    e.CreatedAt
                })
                .ToListAsync();

            var resultList = rawExams.Select(e => new ExamManageListItemViewModel
            {
                Id = e.Id,
                Grade = e.Grade,
                Title = e.Title,
                Description = e.Description,
                AccessCode = e.AccessCode,
                QuestionMatrixJson = e.QuestionMatrixJson,
                DurationMinutes = e.DurationMinutes,
                MaxAttempts = e.MaxAttempts,
                IsPublished = e.IsPublished,
                QuestionCount = e.QuestionCount,
                EffectiveQuestionCount = ExamQuestionMatrix.GetEffectiveCount(e.QuestionMatrixJson, e.QuestionCount, e.ActiveTypes),
                TotalScore = e.TotalScore,
                AttemptCount = e.AttemptCount,
                CreatedAtText = e.CreatedAt.ToString("dd/MM/yyyy HH:mm")
            }).ToList();

            return model_Result<List<ExamManageListItemViewModel>>.Success(resultList);
        }

        public async Task<model_Result<ExamDetailForEditViewModel>> GetExamDetailForEditAsync(
            int examId,
            UserSessionModel currentUser = null)
        {
            if (examId <= 0)
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Mã kỳ kiểm tra không hợp lệ.");
            }

            var exam = await ManagedExams(currentUser)
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == examId);

            if (exam == null)
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (!AccessScopeService.CanAccessExamSchool(currentUser, exam.SchoolId) ||
                !_accessScope.CanAccessTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Bạn không có quyền xem chi tiết kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            var detailVm = new ExamDetailForEditViewModel
            {
                Id = exam.Id,
                SchoolId = exam.SchoolId,
                SubjectId = exam.SubjectId,
                Grade = exam.Grade,
                Title = exam.Title,
                Description = exam.Description,
                AccessCode = exam.AccessCode,
                QuestionMatrixJson = exam.QuestionMatrixJson,
                DurationMinutes = exam.DurationMinutes,
                MaxAttempts = exam.MaxAttempts,
                ShuffleQuestions = exam.ShuffleQuestions,
                ShuffleOptions = exam.ShuffleOptions,
                EnableFocusMonitoring = exam.EnableFocusMonitoring,
                AllowStudentViewResult = exam.AllowStudentViewResult,
                IsPublished = exam.IsPublished,
                Questions = exam.ExamQuestions
                    .Where(eq => eq.Question != null && AccessScopeService.CanSchoolAdminReadMaterial(currentUser, eq.Question.SchoolId))
                    .OrderBy(eq => eq.OrderIndex)
                    .Select(eq => new ExamQuestionDetailPickItem
                    {
                        QuestionId = eq.QuestionId,
                        Grade = eq.Question.Grade,
                        QuestionType = eq.Question.QuestionType,
                        QuestionTypeName = GetQuestionTypeFriendlyName(eq.Question.QuestionType),
                        ContentHtml = RichTextHtml.Sanitize(eq.Question.ContentHtml),
                        Score = eq.Score,
                        OrderIndex = eq.OrderIndex
                    })
                    .ToList()
            };

            return model_Result<ExamDetailForEditViewModel>.Success(detailVm);
        }

        public async Task<model_Result<bool>> ToggleExamPublishStatusAsync(int examId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<bool>.Fail("Bạn không có quyền thay đổi trạng thái kỳ kiểm tra.");
            }

            var exam = await ManagedExams(currentUser).FirstOrDefaultAsync(e => e.Id == examId);
            if (exam == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (!AccessScopeService.CanAccessExamSchool(currentUser, exam.SchoolId) ||
                !_accessScope.CanModifyTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<bool>.Fail("Bạn không có quyền bật/tắt kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            exam.IsPublished = !exam.IsPublished;
            await _db.SaveChangesAsync();

            string msg = exam.IsPublished
                ? $"Đã BẬT kỳ kiểm tra \"{exam.Title}\" cho học sinh."
                : $"Đã TẮT (ẩn) kỳ kiểm tra \"{exam.Title}\".";

            return model_Result<bool>.Success(exam.IsPublished, msg);
        }

        public async Task<model_Result<string>> UpdateExamAccessCodeAsync(int examId, string accessCode)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<string>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<string>.Fail("Bạn không có quyền cập nhật mã kỳ kiểm tra.");
            }

            string cleanCode = string.IsNullOrWhiteSpace(accessCode) ? null : accessCode.Trim();
            if (cleanCode != null && cleanCode.Length > 50)
            {
                return model_Result<string>.Fail("Mã kỳ kiểm tra không được vượt quá 50 ký tự.");
            }

            var exam = await ManagedExams(currentUser).FirstOrDefaultAsync(e => e.Id == examId);
            if (exam == null)
            {
                return model_Result<string>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (!AccessScopeService.CanAccessExamSchool(currentUser, exam.SchoolId) ||
                !_accessScope.CanModifyTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<string>.Fail("Bạn không có quyền cập nhật mã kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            exam.AccessCode = cleanCode;
            await _db.SaveChangesAsync();

            string msg = string.IsNullOrEmpty(cleanCode)
                ? "Đã gỡ bỏ yêu cầu mã kỳ kiểm tra."
                : $"Đã cập nhật mã kỳ kiểm tra thành: {cleanCode}";

            return model_Result<string>.Success(cleanCode, msg);
        }

        private static string GetQuestionTypeFriendlyName(QuestionType qType)
        {
            switch (qType)
            {
                case QuestionType.SingleChoice:
                    return "1 lựa chọn đúng";
                case QuestionType.MultipleChoice:
                    return "Nhiều lựa chọn đúng";
                case QuestionType.TrueFalseCluster:
                    return "Đúng / Sai (4 ý)";
                case QuestionType.FillInBlankDragDrop:
                    return "Điền từ kéo thả";
                case QuestionType.Matching:
                    return "Ghép nối cột A - B";
                case QuestionType.CloudPractice:
                    return "Thực hành (Docs/Sheets/Slides/draw.io)";
                case QuestionType.Ordering:
                    return "Sắp xếp thứ tự";
                default:
                    return qType.ToString();
            }
        }

        public async Task<model_Result<QuestionUpsertViewModel>> GetQuestionDetailAsync(
            int questionId,
            UserSessionModel currentUser = null)
        {
            if (questionId <= 0)
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Mã câu hỏi không hợp lệ.");
            }

            var question = await ManagedQuestions(currentUser)
                .AsNoTracking()
                .Where(q => q.Id == questionId && q.IsActive)
                .Select(q => new
                {
                    q.Id,
                    q.Grade,
                    q.QuestionType,
                    q.Difficulty,
                    q.ScoringRule,
                    q.ContentHtml,
                    q.OptionsJson,
                    q.UploadedTemplateName,
                    q.AnswerKeyJson,
                    q.ExplanationHtml,
                    q.SchoolId,
                    q.SubjectId
                })
                .FirstOrDefaultAsync();

            if (question == null)
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Không tìm thấy câu hỏi hoặc câu hỏi đã bị vô hiệu hóa.");
            }

            if (currentUser != null && !_accessScope.CanAccessTeachingMaterial(currentUser, question.SchoolId, question.SubjectId))
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Bạn không có quyền xem chi tiết câu hỏi thuộc trường hoặc môn học khác.");
            }

            return model_Result<QuestionUpsertViewModel>.Success(new QuestionUpsertViewModel
            {
                Id = question.Id,
                SubjectId = question.SubjectId,
                Grade = question.Grade,
                QuestionType = question.QuestionType,
                Difficulty = question.Difficulty,
                ScoringRule = question.ScoringRule,
                ContentHtml = RichTextHtml.Sanitize(question.ContentHtml),
                OptionsJson = ExamOptionDisplay.FormatObjectJson(question.OptionsJson),
                TemplateFileName = question.UploadedTemplateName,
                TemplateRevision = TemplateRevision(ReadPracticeOptions(question.QuestionType, question.OptionsJson)?.TemplateFileId),
                AnswerKeyJson = ExamOptionDisplay.FormatObjectJson(question.AnswerKeyJson),
                ExplanationHtml = RichTextHtml.Sanitize(question.ExplanationHtml)
            });
        }
    }
}