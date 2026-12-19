using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.SessionState;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Admin;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller cổng học tập trung tâm của Học sinh (StudentPortal).
    /// </summary>
    [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
    public class StudentPortalController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IDashboardService _dashboardService;

        public StudentPortalController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerify = new AuthVerificationService(_db, _sessionHelper);
            var cloudProvider = new GoogleDriveStorageProvider();
            _dashboardService = new DashboardService(_db, authVerify, cloudProvider);
        }

        [HttpGet]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _dashboardService.GetStudentDashboardAsync(currentUser);
            return View(result.Data);
        }

        [HttpGet]
        public async Task<ActionResult> ExamHistory(int page = 1)
        {
            var result = await _dashboardService.GetStudentExamHistoryAsync(_sessionHelper.GetCurrentSession(), page);
            if (!result.IsSuccess) return new HttpStatusCodeResult(403);
            return View(result.Data);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _db?.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Controller bàn làm việc tổng hợp của Giáo viên (TeacherDashboard).
    /// </summary>
    [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
    public class TeacherDashboardController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IDashboardService _dashboardService;
        private readonly IExamWorkflowService _examService;
        private readonly ExamPracticeGradeImportService _practiceGradeImportService;
        private readonly IGeminiGradingClient _geminiClient;
        private readonly ExamGeminiDrawioGradingService _geminiGrading;
        private readonly IActivationReissueService _reissueService;

        public TeacherDashboardController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerify = new AuthVerificationService(_db, _sessionHelper);
            var cloudProvider = new GoogleDriveStorageProvider();
            _dashboardService = new DashboardService(_db, authVerify, cloudProvider);
            var practiceService = new ExamPracticeService(_db, authVerify, cloudProvider);
            var examService = new ExamWorkflowService(_db, authVerify, new QuestionStrategyFactory(), practiceService: practiceService);
            _examService = examService;
            _practiceGradeImportService = new ExamPracticeGradeImportService(_db, examService);
            _geminiClient = GradingClient.Create();
            _geminiGrading = new ExamGeminiDrawioGradingService(_db, practiceService, _geminiClient,
                examService.FinalizeExpiredAttemptsForExamAsync);
            _reissueService = new ActivationReissueService(_db);
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _dashboardService.GetTeacherDashboardAsync(currentUser);
            if (currentUser != null && currentUser.ShouldPromptTeacherGoogleLink)
            {
                currentUser.ShouldPromptTeacherGoogleLink = false;
                _sessionHelper.SetSession(currentUser);
            }
            if (currentUser != null)
                TeacherDashboardExpirySweep.Schedule(currentUser.UserId);
            return View(result.Data);
        }

        [HttpGet]
        public async Task<ActionResult> PracticalGrading(int? gradeLevel = null, int? examId = null, int? classId = null)
        {
            Response.Cache.SetNoStore();
            var result = await _examService.GetPracticalGradingQueueAsync(_sessionHelper.GetCurrentSession(),
                gradeLevel, examId, classId);
            if (!result.IsSuccess) return new HttpStatusCodeResult(403);
            return View(result.Data);
        }

        [HttpGet]
        public async Task<ActionResult> PracticalGradingData(int? gradeLevel = null, int? examId = null, int? classId = null)
        {
            Response.Cache.SetNoStore();
            var result = await _examService.GetPracticalGradingQueueAsync(_sessionHelper.GetCurrentSession(),
                gradeLevel, examId, classId);
            if (!result.IsSuccess) return new HttpStatusCodeResult(403);
            var json = Json(result.Data, JsonRequestBehavior.AllowGet);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        /// <summary>
        /// Thu hồi quyền chỉnh sửa và khóa các tệp thực hành đang mở của một Lớp học và Chủ đề cụ thể.
        /// </summary>
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> LockAllOpenPractices(int classId, int topicId)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _dashboardService.LockOpenPracticesByClassAndTopicAsync(classId, topicId, currentUser);
            return Json(result);
        }

        [HttpGet]
        public async Task<ActionResult> ExportExamResults(int examId, string schoolYear = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            await _examService.FinalizeExpiredAttemptsForExamAsync(examId, currentUser);
            var result = await _dashboardService.ExportExamResultsAsync(examId, currentUser, schoolYear);
            if (!result.IsSuccess)
            {
                Response.StatusCode = 403;
                return Content(result.Message, "text/plain", System.Text.Encoding.UTF8);
            }
            return File(result.Data.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", result.Data.FileName);
        }

        [HttpGet]
        public async Task<ActionResult> DownloadPracticeGradeTemplate(int examId, int? classId = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            await _examService.FinalizeExpiredAttemptsForExamAsync(examId, currentUser);
            var result = await _practiceGradeImportService.BuildTemplateAsync(examId, classId, currentUser);
            if (!result.IsSuccess)
            {
                Response.StatusCode = 403;
                return Content(result.Message, "text/plain", System.Text.Encoding.UTF8);
            }
            return File(result.Data.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", result.Data.FileName);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewPracticeGradeImport(int examId, HttpPostedFileBase file)
        {
            string fileError = ValidateUploadedExcelFile(file);
            if (fileError != null)
                return Json(model_Result<object>.Fail(fileError));

            var currentUser = _sessionHelper.GetCurrentSession();
            await _examService.FinalizeExpiredAttemptsForExamAsync(examId, currentUser);
            var result = await _practiceGradeImportService.PreviewImportAsync(examId, file.InputStream, currentUser);
            var json = Json(result);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CommitPracticeGradeImport(int examId, HttpPostedFileBase file)
        {
            string fileError = ValidateUploadedExcelFile(file);
            if (fileError != null)
                return Json(model_Result<object>.Fail(fileError));

            var currentUser = _sessionHelper.GetCurrentSession();
            await _examService.FinalizeExpiredAttemptsForExamAsync(examId, currentUser);
            var result = await _practiceGradeImportService.CommitImportAsync(examId, file.InputStream, currentUser);
            var json = Json(result);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        private static string ValidateUploadedExcelFile(HttpPostedFileBase file)
        {
            if (file == null || file.ContentLength <= 0)
                return "Vui lòng chọn tệp Excel (.xlsx) cần nhập.";
            if (file.ContentLength > ExamPracticeGradeWorkbook.MaxFileBytes)
                return "Tệp Excel vượt quá dung lượng tối đa 2 MB.";
            string ext = Path.GetExtension(file.FileName ?? string.Empty);
            if (!string.Equals(ext, ".xlsx", StringComparison.OrdinalIgnoreCase))
                return "Chỉ hỗ trợ định dạng tệp Excel .xlsx.";
            return null;
        }

        [HttpGet]
        public async Task<JsonResult> GeminiGradingStatus(int? examId = null, int? classId = null, bool sheets = true)
        {
            Response.Cache.SetNoStore();
            int[] questionIds = null;
            Guid? regradeJobId = null;
            if (examId.HasValue && classId.HasValue)
            {
                var teacher = _sessionHelper.GetCurrentSession();
                var selection = await _geminiGrading.GetSelectionAsync(examId.Value, classId.Value, teacher, sheets);
                if (selection == null)
                    return Json(model_Result<object>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này."),
                        JsonRequestBehavior.AllowGet);
                if (sheets)
                    questionIds = await _geminiGrading.GetSheetsQuestionIdsAsync(examId.Value, classId.Value, selection.SchoolId);
                regradeJobId = ExamGeminiGradingJobs.FindRegrade(examId.Value, classId.Value, sheets, teacher, Session.SessionID);
            }
            return Json(new { configured = _geminiClient.Configured, model = _geminiClient.Configured ? _geminiClient.Model : null,
                questionIds, regradeJobId },
                JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CheckAiGradingConnections(int examId, int classId, bool sheets)
        {
            Response.Cache.SetNoStore();
            var teacher = _sessionHelper.GetCurrentSession();
            if (await _geminiGrading.GetSelectionAsync(examId, classId, teacher, sheets) == null)
                return Json(model_Result<object>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này."));
            var providers = await GradingClient.CheckConnectionsAsync(sheets);
            return Json(new { activeProvider = _geminiClient is OpenRouterHttpClient ? "OpenRouter" : "Gemini", providers });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ContinueGeminiRegrade(Guid jobId)
        {
            if (!_geminiClient.Configured)
                return Json(model_Result<Guid>.Fail("Gemini chưa được cấu hình trên máy chủ."));
            var teacher = _sessionHelper.GetCurrentSession();
            var job = ExamGeminiGradingJobs.Find(jobId, teacher, Session.SessionID);
            if (job == null || await _geminiGrading.GetSelectionAsync(job.ExamId, job.ClassId, teacher, job.Sheets) == null)
                return Json(model_Result<Guid>.Fail("Không còn lượt chấm lại chưa hoàn tất để tiếp tục."));
            return Json(ExamGeminiGradingJobs.ContinueRegrade(jobId, teacher, Session.SessionID));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> GradeDrawioWithGemini(int? examId, int? classId, bool onlyUngraded = true) =>
            StartGeminiGradingAsync(examId, classId, onlyUngraded, sheets: false);

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> GradeSheetsWithGemini(int? examId, int? classId, HttpPostedFileBase gradingFile,
            bool onlyUngraded = true, int? questionId = null) =>
            StartGeminiGradingAsync(examId, classId, onlyUngraded, sheets: true, gradingFile: gradingFile, questionId: questionId);

        private async Task<JsonResult> StartGeminiGradingAsync(int? examId, int? classId, bool onlyUngraded, bool sheets,
            HttpPostedFileBase gradingFile = null, int? questionId = null)
        {
            if (!_geminiClient.Configured)
                return Json(model_Result<Guid>.Fail("Gemini chưa được cấu hình trên máy chủ."));
            var teacher = _sessionHelper.GetCurrentSession();
            var selection = examId.HasValue && classId.HasValue
                ? await _geminiGrading.GetSelectionAsync(examId.Value, classId.Value, teacher, sheets) : null;
            if (selection == null)
                return Json(model_Result<Guid>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này."));
            SheetsGradingWorkbook workbook = null;
            if (sheets)
            {
                var questionIds = await _geminiGrading.GetSheetsQuestionIdsAsync(examId.Value, classId.Value, selection.SchoolId);
                questionId = ExamGeminiDrawioGradingService.SelectSheetsQuestion(questionIds, questionId);
                if (!questionId.HasValue)
                    return Json(model_Result<Guid>.Fail(questionIds.Length == 0 ? "Không có câu hỏi Excel/Sheets nào trong lớp này."
                        : "Vui lòng chọn câu hỏi Excel/Sheets hợp lệ cần chấm."));
                if (gradingFile == null || string.IsNullOrWhiteSpace(gradingFile.FileName) ||
                    !gradingFile.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                    return Json(model_Result<Guid>.Fail("Vui lòng chọn tệp chấm điểm định dạng .xlsx."));
                try
                {
                    workbook = SheetsGradingWorkbook.ReadGradingFile(gradingFile.InputStream);
                }
                catch (InvalidDataException ex)
                {
                    return Json(model_Result<Guid>.Fail(ex.Message));
                }
            }
            string customCriteria = sheets ? null : Request.Unvalidated.Form["customCriteria"];
            if (customCriteria?.Length > ExamGeminiDrawioGradingService.MaxCriteriaLength)
                return Json(model_Result<Guid>.Fail("Tiêu chí bổ sung không được vượt quá 4.000 ký tự."));
            return Json(ExamGeminiGradingJobs.Start(examId.Value, classId.Value, onlyUngraded, customCriteria, teacher, Session.SessionID, workbook, questionId));
        }

        [HttpGet]
        public async Task<JsonResult> GeminiGradingProgress(Guid id)
        {
            Response.Cache.SetNoStore();
            var teacher = _sessionHelper.GetCurrentSession();
            var job = ExamGeminiGradingJobs.Find(id, teacher, Session.SessionID);
            if (job == null || await _geminiGrading.GetSelectionAsync(job.ExamId, job.ClassId, teacher, job.Sheets) == null)
                return Json(model_Result<object>.Fail("Không còn tìm thấy lượt chấm Gemini. Máy chủ có thể đã khởi động lại hoặc kết quả đã hết hạn."),
                    JsonRequestBehavior.AllowGet);

            var result = Json(job.Result ?? model_Result<GeminiGradingPreview>.Success(null), JsonRequestBehavior.AllowGet);
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> ApplyGeminiDrawioGrades(int? examId, int? classId, Guid? jobId) =>
            ApplyGeminiGradesAsync(examId, classId, jobId, sheets: false);

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> ApplyGeminiSheetsGrades(int? examId, int? classId, Guid? jobId) =>
            ApplyGeminiGradesAsync(examId, classId, jobId, sheets: true);

        private async Task<JsonResult> ApplyGeminiGradesAsync(int? examId, int? classId, Guid? jobId, bool sheets)
        {
            string rawGrades = Request.Unvalidated.Form["grades"];
            if (!examId.HasValue || !classId.HasValue || string.IsNullOrWhiteSpace(rawGrades) || rawGrades.Length > 2_200_000)
                return Json(model_Result<object>.Fail("Danh sách điểm không hợp lệ."));
            GeminiApprovedGrade[] grades;
            try
            {
                grades = JsonConvert.DeserializeObject<GeminiApprovedGrade[]>(rawGrades);
            }
            catch (JsonException)
            {
                return Json(model_Result<object>.Fail("Danh sách điểm không hợp lệ."));
            }
            var teacher = _sessionHelper.GetCurrentSession();
            var job = jobId.HasValue ? ExamGeminiGradingJobs.Find(jobId.Value, teacher, Session.SessionID) : null;
            var preview = job?.Result?.Data;
            if (preview == null || job.ExamId != examId || job.ClassId != classId || job.Sheets != sheets)
                return Json(model_Result<object>.Fail("Không còn tìm thấy bảng xem trước này. Hãy chạy lại lượt chấm Gemini."));
            if (!ExamGeminiDrawioGradingService.WerePreviewed(preview, grades))
                return Json(model_Result<object>.Fail("Chỉ có thể lưu các điểm có trong bảng xem trước."));
            var result = await _geminiGrading.ApplyAsync(examId.Value, classId.Value, grades, teacher, sheets);
            if (result.IsSuccess)
                preview.RecordAppliedGrades(grades, result.Data);
            return Json(result);
        }

        [HttpGet]
        public async Task<JsonResult> StudentAccounts(int classId)
        {
            var result = await _reissueService.ListStudentAccountsAsync(classId, _sessionHelper.GetCurrentSession());
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ResetStudentPassword(int studentId)
        {
            return Json(await _reissueService.ResetStudentPasswordAsync(studentId, _sessionHelper.GetCurrentSession()));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ActivateStudentWithDefaultPassword(int studentId)
        {
            return Json(await _reissueService.ActivateStudentWithDefaultPasswordAsync(studentId, _sessionHelper.GetCurrentSession()));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ReissueActivationCodes(int[] userIds)
        {
            var result = Json(await _reissueService.ReissueAsync(userIds, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DecideStudentLoginHelp(int requestId, bool endSession)
        {
            return Json(await new LoginDeviceGuardService(_db).DecideTeacherHelpAsync(requestId, _sessionHelper.GetCurrentSession(), endSession));
        }

        /// <summary>
        /// API lấy danh sách trạng thái làm bài (Chưa làm / Đang làm / Đã nộp) của cả lớp cho một đề kiểm tra.
        /// </summary>
        [HttpGet]
        public async Task<JsonResult> GetClassExamResults(int classId, int examId)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            await _examService.FinalizeExpiredAttemptsAsync(currentUser);
            var result = await _dashboardService.GetClassExamRosterStatusAsync(classId, examId, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        /// <summary>
        /// API lọc danh sách bài thực hành Google Docs / Sheets theo Lớp học và Chủ đề thực hành.
        /// </summary>
        [HttpGet]
        public async Task<JsonResult> FilterPractices(int? classId, int? topicId)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _dashboardService.FilterStudentPracticesAsync(classId, topicId, currentUser);
            if (!result.IsSuccess) return Json(result, JsonRequestBehavior.AllowGet);

            var count = await _dashboardService.CountOpenPracticesAsync(classId.Value, topicId.Value, currentUser);
            return Json(new { result.IsSuccess, result.Message, result.Data, OpenPracticeCount = count.IsSuccess ? (int?)count.Data : null },
                JsonRequestBehavior.AllowGet);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _db?.Dispose();
            base.Dispose(disposing);
        }
    }

    [SessionState(SessionStateBehavior.ReadOnly)]
    [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
    public sealed class ExamDrawingZipController : Controller
    {
        private readonly ISessionHelper _sessionHelper;

        public ExamDrawingZipController() : this(new SessionHelper()) { }

        internal ExamDrawingZipController(ISessionHelper sessionHelper)
        {
            _sessionHelper = sessionHelper;
        }

        [HttpGet]
        public Task<ActionResult> Download(int? examId, int? classId, Guid? progressToken = null) =>
            DownloadArchive(examId, classId, progressToken, drawingsOnly: true);

        [HttpGet]
        public Task<ActionResult> DownloadSubmissions(int? examId, int? classId, Guid? progressToken = null) =>
            DownloadArchive(examId, classId, progressToken, drawingsOnly: false);

        private async Task<ActionResult> DownloadArchive(int? examId, int? classId, Guid? progressToken, bool drawingsOnly)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");

            if (!examId.HasValue || !classId.HasValue)
                return DownloadError(400, "Vui lòng chọn đầy đủ lớp học và đề kiểm tra.");

            var teacher = _sessionHelper.GetCurrentSession();
            using (var db = new ItExamDbContext())
            {
                var storage = new GoogleDriveStorageProvider();
                var result = drawingsOnly
                    ? await new ExamDrawingZipService(db, new ExamPracticeService(db, new AuthVerificationService(db, _sessionHelper), storage))
                        .BuildAsync(examId.Value, classId.Value, teacher, progressToken)
                    : await new ExamSubmissionZipService(db, storage)
                        .BuildAsync(examId.Value, classId.Value, teacher, progressToken);
                if (!result.IsSuccess)
                    return DownloadError(403, result.Message);
                if (result.Data == null)
                    return DownloadError(404, drawingsOnly
                        ? "Lớp đã chọn chưa có bài làm draw.io đã nộp cho đề kiểm tra này."
                        : "Lớp đã chọn chưa có tệp bài làm đã nộp cho đề kiểm tra này.");

                Response.AddHeader("Content-Length", result.Data.Content.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Response.BufferOutput = false;
                return File(result.Data.Content, "application/zip", result.Data.FileName);
            }
        }

        [HttpGet]
        public ActionResult Progress(Guid? progressToken)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            var progress = ExamDrawingZipService.GetProgress(_sessionHelper.GetCurrentSession(), progressToken);
            if (progress == null)
                return new HttpStatusCodeResult(204);

            return Json(progress, JsonRequestBehavior.AllowGet);
        }

        private ActionResult DownloadError(int statusCode, string message)
        {
            Response.StatusCode = statusCode;
            Response.TrySkipIisCustomErrors = true;
            return Content(message, "text/plain", System.Text.Encoding.UTF8);
        }
    }

    /// <summary>
    /// Controller bảng điều khiển hệ thống dành cho Quản trị viên (AdminDashboard).
    /// </summary>
    [CustomAuth(UserRole.Admin, VerifyWithDatabase = true)]
    public class AdminDashboardController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IDashboardService _dashboardService;

        public AdminDashboardController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerify = new AuthVerificationService(_db, _sessionHelper);
            var cloudProvider = new GoogleDriveStorageProvider();
            _dashboardService = new DashboardService(_db, authVerify, cloudProvider);
        }

        [HttpGet]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _dashboardService.GetAdminDashboardAsync(currentUser);
            return View(result.Data);
        }
       
        protected override void Dispose(bool disposing)
        {
            if (disposing) _db?.Dispose();
            base.Dispose(disposing);
        }
    }
}