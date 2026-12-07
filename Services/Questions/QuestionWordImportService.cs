using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;

namespace itexam_v2.Services.Questions
{
    public interface IQuestionWordImportService
    {
        byte[] BuildTemplate();
        Task<model_Result<QuestionWordImportResultViewModel>> PreviewAsync(
            Stream file,
            string fileName,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule);
        Task<model_Result<QuestionWordImportResultViewModel>> ExecuteAsync(
            Stream file,
            string fileName,
            GradeLevel? grade,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule,
            int? requestedSubjectId = null);
    }

    /// <summary>
    /// Nhập câu hỏi từ tệp Word (.docx) vào Ngân hàng câu hỏi của giáo viên.
    /// Bước lưu luôn đọc và kiểm tra lại tệp trên máy chủ, không tin dữ liệu xem trước từ trình duyệt.
    /// </summary>
    public class QuestionWordImportService : IQuestionWordImportService
    {
        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IQuestionStrategyFactory _strategyFactory;
        private readonly IAccessScopeService _accessScope;

        public QuestionWordImportService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IQuestionStrategyFactory strategyFactory,
            IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _strategyFactory = strategyFactory ?? throw new ArgumentNullException(nameof(strategyFactory));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        public byte[] BuildTemplate()
        {
            return QuestionWordImport.BuildTemplate();
        }

        internal static bool IsValidGrade(GradeLevel? grade)
        {
            return grade.HasValue && Enum.IsDefined(typeof(GradeLevel), grade.Value);
        }

        internal static string ValidateFileBasics(Stream file, string fileName)
        {
            if (file == null)
                return "Vui lòng chọn tệp Word (.docx).";

            if (!string.IsNullOrWhiteSpace(fileName) &&
                !fileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            {
                return "Chỉ hỗ trợ tệp Word định dạng .docx (không hỗ trợ .doc hoặc Excel).";
            }

            return null;
        }

        public async Task<model_Result<QuestionWordImportResultViewModel>> PreviewAsync(
            Stream file,
            string fileName,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule)
        {
            var prepared = await PrepareAsync(file, fileName, defaultDifficulty, defaultScoringRule);
            if (!prepared.IsSuccess)
                return model_Result<QuestionWordImportResultViewModel>.Fail(prepared.Message);

            var vm = BuildSummary(prepared.Data.Items);
            vm.Rows = prepared.Data.Items.Select(QuestionWordImport.ToResult).ToList();

            string msg = vm.ErrorQuestions == 0
                ? "Tất cả " + vm.ValidQuestions + " câu hỏi hợp lệ. Hãy chọn Khối lớp rồi bấm lưu."
                : vm.ErrorQuestions + " câu bị lỗi, " + vm.ValidQuestions + " câu hợp lệ.";

            return model_Result<QuestionWordImportResultViewModel>.Success(vm, msg);
        }

        public async Task<model_Result<QuestionWordImportResultViewModel>> ExecuteAsync(
            Stream file,
            string fileName,
            GradeLevel? grade,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule,
            int? requestedSubjectId = null)
        {
            if (!IsValidGrade(grade))
                return model_Result<QuestionWordImportResultViewModel>.Fail("Vui lòng chọn Khối lớp cho bộ câu hỏi trước khi lưu vào cơ sở dữ liệu.");

            var prepared = await PrepareAsync(file, fileName, defaultDifficulty, defaultScoringRule);
            if (!prepared.IsSuccess)
                return model_Result<QuestionWordImportResultViewModel>.Fail(prepared.Message);

            var currentUser = prepared.Data.CurrentUser;
            int? schoolId = currentUser.SchoolId;
            if (!schoolId.HasValue || !await _db.Schools.AnyAsync(s => s.Id == schoolId && s.IsActive))
                return model_Result<QuestionWordImportResultViewModel>.Fail("Tài khoản giáo viên chưa gắn trường đang hoạt động.");

            int subjectId = requestedSubjectId ?? _accessScope.GetEffectiveTeacherSubjectId(currentUser);
            if (!_accessScope.CanModifyTeachingMaterial(currentUser, schoolId, subjectId))
                return model_Result<QuestionWordImportResultViewModel>.Fail("Bạn không có quyền nhập câu hỏi cho môn học này.");
            var vm = BuildSummary(prepared.Data.Items);

            var validPairs = new List<Tuple<QuestionWordImportRowResult, Question>>();
            foreach (var item in prepared.Data.Items)
            {
                var row = QuestionWordImport.ToResult(item);
                vm.Rows.Add(row);
                if (!item.IsValid || !item.QuestionType.HasValue) continue;

                var entity = new Question
                {
                    Grade = grade.Value,
                    QuestionType = item.QuestionType.Value,
                    Difficulty = item.Difficulty,
                    ScoringRule = item.ScoringRule,
                    ContentHtml = item.ContentHtml,
                    OptionsJson = item.OptionsJson,
                    AnswerKeyJson = item.AnswerKeyJson,
                    ExplanationHtml = item.ExplanationHtml,
                    IsActive = true,
                    SchoolId = schoolId,
                    SubjectId = subjectId,
                    CreatedByUserId = currentUser.UserId,
                    CreatedAt = DateTime.Now
                };

                _db.Questions.Add(entity);
                validPairs.Add(Tuple.Create(row, entity));
            }

            if (validPairs.Count == 0)
            {
                return model_Result<QuestionWordImportResultViewModel>.Fail("Không có câu hỏi hợp lệ nào để lưu.");
            }

            await _db.SaveChangesAsync();

            foreach (var pair in validPairs)
            {
                pair.Item1.Status = "created";
                pair.Item1.Message = "Đã lưu vào Ngân hàng câu hỏi.";
                pair.Item1.CreatedQuestionId = pair.Item2.Id;
                vm.CreatedQuestions++;
            }

            string summaryMsg = "Đã lưu " + vm.CreatedQuestions + " câu hỏi vào Khối " + (int)grade.Value +
                (vm.ErrorQuestions > 0 ? " (" + vm.ErrorQuestions + " câu lỗi bị bỏ qua)." : ".");

            return model_Result<QuestionWordImportResultViewModel>.Success(vm, summaryMsg);
        }

        private async Task<model_Result<PreparedImport>> PrepareAsync(
            Stream file,
            string fileName,
            QuestionDifficulty defaultDifficulty,
            QuestionScoringRule defaultScoringRule)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
                return model_Result<PreparedImport>.SessionFail(verifySession.VerifyStatus, verifySession.Message);

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher)
                return model_Result<PreparedImport>.Fail("Chỉ Giáo viên mới có quyền nhập câu hỏi từ Word.");

            string basicError = ValidateFileBasics(file, fileName);
            if (basicError != null)
                return model_Result<PreparedImport>.Fail(basicError);

            var copy = CopyLimited(file, QuestionWordImport.MaxFileBytes);
            if (copy == null)
                return model_Result<PreparedImport>.Fail("Tệp vượt quá giới hạn " + (QuestionWordImport.MaxFileBytes / 1024 / 1024) + " MB.");

            var difficulty = Enum.IsDefined(typeof(QuestionDifficulty), defaultDifficulty)
                ? defaultDifficulty
                : QuestionDifficulty.Medium;
            var scoringRule = Enum.IsDefined(typeof(QuestionScoringRule), defaultScoringRule)
                ? defaultScoringRule
                : QuestionScoringRule.AllOrNothing;

            using (copy)
            {
                var parsed = QuestionWordImport.Parse(copy, difficulty, scoringRule, _strategyFactory);
                if (!parsed.IsSuccess)
                    return model_Result<PreparedImport>.Fail(parsed.Message);

                return model_Result<PreparedImport>.Success(new PreparedImport
                {
                    CurrentUser = currentUser,
                    Items = parsed.Data
                });
            }
        }

        private static MemoryStream CopyLimited(Stream source, int maxBytes)
        {
            var ms = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            long total = 0;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    ms.Dispose();
                    return null;
                }
                ms.Write(buffer, 0, read);
            }
            ms.Position = 0;
            return ms;
        }

        private static QuestionWordImportResultViewModel BuildSummary(List<QuestionWordImportItem> items)
        {
            return new QuestionWordImportResultViewModel
            {
                TotalQuestions = items.Count,
                ValidQuestions = items.Count(i => i.IsValid),
                ErrorQuestions = items.Count(i => !i.IsValid)
            };
        }

        private sealed class PreparedImport
        {
            public UserSessionModel CurrentUser { get; set; }
            public List<QuestionWordImportItem> Items { get; set; }
        }
    }
}
