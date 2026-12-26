using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using itexam_v2.App_Start;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller điều phối hoạt động làm bài kiểm tra của Học sinh và xem kết quả theo chuẩn Thin Controller.
    /// </summary>
    [CustomAuth(UserRole.Student, UserRole.Teacher, DeferToSubmitAuthorization = true)]
    public class ExamController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly ExamWorkflowService _examService;
        private readonly IExamPracticeService _practiceService;
        private readonly IPracticeGradingGrantService _gradingGrantService;
        private readonly GoogleDriveStorageProvider _storage;
        private readonly IQuestionIssueReportService _issueReportService;
        private readonly IWrongQuestionPracticeService _wrongQuestionService;

        public ExamController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var services = new ExamRequestServices(_db, _sessionHelper);
            _storage = services.Storage;
            _practiceService = services.Practice;
            _gradingGrantService = new PracticeGradingGrantService(_db, _storage);
            _examService = services.Workflow;
            _issueReportService = new QuestionIssueReportService(_db);
            _wrongQuestionService = new WrongQuestionPracticeService(_db, services.Questions);
        }

        /// <summary>
        /// Trang danh sách các bài kiểm tra dành cho Khối (Grade) của học sinh đang đăng nhập.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> Index(int? retakeExamId = null)
        {
            SetExamNavigationHeaders();
            ViewBag.RetakeExamId = retakeExamId;
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _examService.GetAvailableExamsForStudentAsync(currentUser);

            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
            }

            return View(result.Data);
        }

        /// <summary>
        /// Đọc lượt thi hiện có (kể cả khi tải lại trang). GET không tạo hoặc nộp lượt thi.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> TakeExam(int id)
        {
            SetExamNavigationHeaders();
            // Old links containing a code must not render a page at a sensitive URL.
            if (HasAccessCodeQuery())
                return RedirectToAction(nameof(TakeExam), new { id });
            var result = await _examService.ReadExistingAttemptAsync(id);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            if (result.Data.IsFinalized)
                return RedirectToAction("Result", new { id = result.Data.AttemptId });
            return View(result.Data);
        }

        /// <summary>Chỉ tạo/tiếp tục lượt thi bằng hành động POST đã được xác thực.</summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> StartExam(int id, bool resumeOnly = false)
        {
            SetExamNavigationHeaders();
            // Do not use the MVC value provider for the room code: it also reads the query string.
            // Read only this untrusted form field. It is compared, never echoed or rendered.
            var codes = Request.Unvalidated.Form.GetValues("accessCode");
            if (HasAccessCodeQuery() || (codes != null && codes.Length != 1))
            {
                TempData["ErrorMessage"] = "Vui lòng nhập mã vào phòng thi bằng biểu mẫu.";
                return RedirectToAction("Index");
            }
            var result = await _examService.StartOrResumeAttemptAsync(id, codes?.SingleOrDefault(), resumeOnly);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            // Post/Redirect/Get: neither a refresh nor a referrer contains the room code.
            if (result.Data.IsFinalized)
                return RedirectToAction("Result", new { id = result.Data.AttemptId });
            return RedirectToAction(nameof(TakeExam), new { id });
        }


        [ActionName(nameof(StartExam))]
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Head)]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public ActionResult StartExamWrongVerb()
        {
            Response.Cache.SetNoStore();
            Response.TrySkipIisCustomErrors = true;
            Response.AppendHeader("Allow", "POST");
            return new HttpStatusCodeResult(405);
        }

        private bool HasAccessCodeQuery() => Array.Exists(Request.Unvalidated.QueryString.AllKeys,
            key => string.Equals(key, "accessCode", StringComparison.OrdinalIgnoreCase));

        private void SetExamNavigationHeaders()
        {
            Response.Cache.SetNoStore();
            Response.AppendHeader("Referrer-Policy", "no-referrer");
        }

        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<JsonResult> RemainingTime(int attemptId)
        {
            Response.Cache.SetNoStore();
            var result = await _examService.GetRemainingTimeAsync(attemptId, _sessionHelper.GetCurrentSession());
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        /// <summary>
        /// API lưu nháp tự động từng câu trả lời khi học sinh thao tác trên giao diện (AJAX).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveAnswer(SaveAnswerInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<string>.Fail("Dữ liệu câu trả lời không hợp lệ."));
            }

            var result = await _examService.SaveSingleAnswerAsync(input, CustomAuthAttribute.GetVerifiedStudentSession(HttpContext));
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Student)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> LogFocusEvents(LogFocusEventsInputModel input)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<int>.Fail("Dữ liệu giám sát không hợp lệ."));

            return Json(await _examService.LogFocusEventsAsync(input, CustomAuthAttribute.GetVerifiedStudentSession(HttpContext)));
        }

        /// <summary>
        /// API đánh dấu / bỏ đánh dấu câu cần xem lại trong lúc làm bài kiểm tra (AJAX).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ToggleFlagQuestion(ToggleFlagQuestionInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<bool>.Fail("Dữ liệu đánh dấu câu hỏi không hợp lệ."));
            }

            var result = await _examService.ToggleFlagQuestionAsync(input, CustomAuthAttribute.GetVerifiedStudentSession(HttpContext));
            return Json(result);
        }

        /// <summary>
        /// Khu vực ôn tập các câu làm sai từ các bài kiểm tra đã nộp của học sinh (không ảnh hưởng điểm chính thức).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> WrongQuestions(int? examId = null, bool includeMastered = false)
        {
            Response.Cache.SetNoStore();
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _wrongQuestionService.GetWrongQuestionsAsync(currentUser, examId, includeMastered);
            if (!result.IsSuccess || result.Data == null)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            return View(result.Data);
        }

        /// <summary>
        /// API kiểm tra đáp án trong chế độ ôn tập câu làm sai (AJAX, độc lập hoàn toàn với ExamAttempt).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CheckWrongQuestionPractice(WrongQuestionPracticeCheckInputModel input)
        {
            Response.Cache.SetNoStore();
            if (input == null || input.SnapshotAnswerId <= 0)
                return Json(model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail(WrongQuestionPracticeService.StaleSnapshotMessage));
            if (!ModelState.IsValid)
            {
                return Json(model_Result<WrongQuestionPracticeCheckResultViewModel>.Fail("Dữ liệu câu trả lời ôn tập không hợp lệ."));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _wrongQuestionService.CheckPracticeAnswerAsync(input, currentUser);
            var json = Json(result);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        /// <summary>
        /// API nộp bài kiểm tra và chấm điểm tự động (AJAX).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true, ConsolidatesSubmitAuthorization = true)]
        [ValidateAntiForgeryToken(Order = 1)]
        public async Task<JsonResult> SubmitExam(SubmitExamInputModel input)
        {
            Response.Cache.SetNoStore();
            if (!ModelState.IsValid)
            {
                return Json(model_Result<object>.Fail("Dữ liệu nộp bài không hợp lệ."));
            }

            var result = await _examService.SubmitAndGradeExamAsync(input, CustomAuthAttribute.GetVerifiedStudentSession(HttpContext));
            if (!result.IsSuccess)
            {
                return Json(model_Result<object>.Fail(result.Message));
            }

            string resultUrl = Url.Action("Result", "Exam", new { id = result.Data.AttemptId });
            return Json(model_Result<object>.Success(new
            {
                attemptId = result.Data.AttemptId,
                totalScore = result.Data.TotalScore,
                maxScore = result.Data.MaxPossibleScore,
                redirectUrl = resultUrl
            }, "Nộp bài và chấm điểm thành công!"));
        }

        /// <summary>
        /// Mở (hoặc tạo) vùng làm bài thực hành của học sinh cho một câu trong lượt thi đang làm.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> OpenPractice(int attemptId, int questionId)
        {
            try
            {
                return Json(await _practiceService.OpenWorkspaceAsync(attemptId, questionId));
            }
            catch (System.Exception ex) when (DriveBusyException.IsBusy(ex))
            {
                return Json(model_Result<ExamPracticeWorkspaceViewModel>.Fail(DriveBusyException.UserMessage));
            }
            catch (IOException)
            {
                return Json(model_Result<ExamPracticeWorkspaceViewModel>.Fail("Chưa mở được tệp Google. Vui lòng thử lại sau ít phút."));
            }
        }

        /// <summary>
        /// Nhận ảnh PNG học sinh xuất từ draw.io để nộp cho câu thực hành vẽ sơ đồ.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> UploadPracticeImage(int attemptId, int questionId, HttpPostedFileBase image, Guid? requestId = null)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<ExamPracticeWorkspaceViewModel>.Fail("Mã lưu ảnh không hợp lệ."));
            if (image == null || image.ContentLength <= 0 || image.ContentLength > ExamPracticeRules.MaxImageBytes)
                return Json(model_Result<ExamPracticeWorkspaceViewModel>.Fail("Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB)."));

            byte[] content;
            using (var buffer = new MemoryStream())
            {
                await image.InputStream.CopyToAsync(buffer);
                content = buffer.ToArray();
            }
            return Json(await _practiceService.UploadDrawingAsync(attemptId, questionId, content, requestId));
        }

        /// <summary>
        /// Xem bài làm thực hành đã thu (ảnh PNG hoặc PDF) trong phạm vi được xem kết quả lượt thi.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> PracticeArtifact(int attemptId, int questionId)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            var result = await _examService.GetPracticeArtifactAsync(attemptId, questionId, _sessionHelper.GetCurrentSession());
            if (!result.IsSuccess)
                return HttpNotFound();
            string contentType = result.Data.ContentType == "image/png" ? "image/png" : "application/pdf";
            return File(result.Data.Content, contentType);
        }

        /// <summary>
        /// Cấp quyền chỉ xem tạm thời trên tệp Google Drive gốc đã khóa cho đúng giáo viên phụ trách để chấm bài.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> OpenOriginalPractice(int attemptId, int questionId)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            var result = await _gradingGrantService.GrantExamArtifactAccessAsync(
                attemptId, questionId, _sessionHelper.GetCurrentSession());
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Result", new { id = attemptId });
            }

            return Redirect(result.Data.ViewUrl);
        }


        [ActionName(nameof(OpenOriginalPractice))]
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Head)]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public ActionResult OpenOriginalPracticeWrongVerb()
        {
            Response.Cache.SetNoStore();
            Response.TrySkipIisCustomErrors = true;
            Response.AppendHeader("Allow", "POST");
            return new HttpStatusCodeResult(405);
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> OriginalPracticeContent(int attemptId, int questionId, bool pdf = false, bool googleOptions = false)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            var access = await _gradingGrantService.GetOriginalExamArtifactAsync(
                attemptId, questionId, _sessionHelper.GetCurrentSession());
            if (!access.IsSuccess)
            {
                if (access.Message != PracticeGradingGrantService.GoogleLinkRequiredMessage)
                    return HttpNotFound();
                Response.StatusCode = 403;
                Response.TrySkipIisCustomErrors = true;
                return Content(PracticeGradingGrantService.GoogleLinkRequiredMessage, "text/plain", Encoding.UTF8);
            }

            var (artifact, cutoff) = access.Data;
            if (googleOptions && pdf)
                return HttpNotFound();
            string mimeType = PracticeOriginalPreview.GetExportMimeType(artifact.AppType, pdf);
            if (mimeType == null)
                return HttpNotFound();

            try
            {
                if (googleOptions)
                {
                    if (!await _storage.HasLockedPracticeLinkReaderAsync(artifact.CloudFileId, artifact.PermissionId, cutoff))
                        return Json(new { viewUrl = (string)null }, JsonRequestBehavior.AllowGet);

                    string viewUrl = PracticeGradingGrantService.BuildViewOnlyUrl(artifact.AppType, artifact.CloudFileId);
                    string embedUrl = artifact.AppType == WorkspaceAppType.GoogleSheets
                        ? viewUrl.Substring(0, viewUrl.Length - "/view".Length) + "/preview"
                        : null;
                    return Json(new { viewUrl, embedUrl }, JsonRequestBehavior.AllowGet);
                }

                var source = await _storage.ExportLockedPracticeAsync(artifact.CloudFileId, artifact.PermissionId, mimeType, cutoff);
                if (mimeType == PracticeOriginalPreview.PdfMimeType)
                    return File(source, mimeType);

                using (source)
                {
                    string html = PracticeOriginalPreview.RenderArchive(source, sheetsStyle: artifact.AppType == WorkspaceAppType.GoogleSheets);
                    Response.AppendHeader("Content-Security-Policy",
                        "sandbox; frame-ancestors 'self'; " + PracticeOriginalPreview.ContentPolicy);
                    return Content(html, "text/html", Encoding.UTF8);
                }
            }
            catch (Exception ex) when (DriveBusyException.IsBusy(ex) || ex is IOException || ex is InvalidDataException ||
                ex is ArgumentException || ex is InvalidOperationException || ex is Google.GoogleApiException ||
                ex is System.Configuration.ConfigurationErrorsException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "Exam original preview failed: attempt={0}, question={1}, type={2}, exception={3}",
                    attemptId, questionId, mimeType, ex.GetType().Name);
                Response.StatusCode = DriveBusyException.IsBusy(ex) ? 503 : 502;
                Response.TrySkipIisCustomErrors = true;
                return Content("Không thể tải bản xem. Vui lòng thử lại.", "text/plain", Encoding.UTF8);
            }
        }

        /// <summary>
        /// Giáo viên chấm điểm câu thực hành; tổng điểm lượt thi được tính lại ngay.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> GradePracticeAnswer([Bind(Exclude = "Score")] PracticeGradeInputModel input, string score)
        {
            if (input == null || !ModelState.IsValid || !ExamWorkflowService.TryParseGradeScore(score, out var parsedScore))
                return Json(model_Result<decimal>.Fail("Dữ liệu chấm điểm không hợp lệ."));
            input.Score = parsedScore;
            return Json(await _examService.GradePracticeAnswerAsync(input, _sessionHelper.GetCurrentSession()));
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> RecheckPractice(int attemptId, int questionId)
        {
            return Json(await _examService.RecheckPracticeAsync(attemptId, questionId, _sessionHelper.GetCurrentSession()));
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> AttemptPracticeGradeDetails(int? attemptId)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            return Json(await _examService.GetAttemptPracticeGradeDetailsAsync(attemptId, _sessionHelper.GetCurrentSession()),
                JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> GradeAttempt(ExamAttemptGradeInputModel input)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<decimal>.Fail("Dữ liệu chấm điểm không hợp lệ."));
            return Json(await _examService.GradeAttemptAsync(input, _sessionHelper.GetCurrentSession()));
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> VoidAttempt(VoidExamAttemptInputModel input)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<int>.Fail("Thông tin hủy kết quả không hợp lệ."));
            return Json(await _examService.VoidAttemptAsync(input, _sessionHelper.GetCurrentSession()));
        }

        /// <summary>
        /// Trang xem điểm và lời giải chi tiết sau khi nộp bài (Hỗ trợ cả Học sinh và Giáo viên/Admin).
        /// Tự động xác định đường dẫn quay lại an toàn dựa trên vai trò người dùng.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> Result(int id, string returnUrl = null, bool practiceOnly = false)
        {
            Response.Cache.SetNoStore();
            var currentUser = _sessionHelper.GetCurrentSession();
            string safeBackUrl = ResolveSafeBackUrl(currentUser, returnUrl);

            var result = await _examService.GetAttemptResultAsync(id, currentUser);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return Redirect(safeBackUrl);
            }

            ViewBag.BackUrl = safeBackUrl;
            ViewBag.PracticeOnly = practiceOnly && currentUser != null && currentUser.IsTeacher;
            ViewBag.BackButtonText = !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? "Quay lại"
                : (currentUser != null && (currentUser.IsTeacher || currentUser.IsAdmin))
                    ? "Quay lại Bàn làm việc GV"
                    : "Về danh sách đề kiểm tra";

            return View(result.Data);
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ReportQuestionIssue(SubmitQuestionIssueReportInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<int>.Fail("Vui lòng nhập đầy đủ mô tả lỗi (tối thiểu 5 ký tự)."));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _issueReportService.SubmitReportAsync(input, currentUser);
            return Json(result);
        }

        /// <summary>
        /// Xác định đường dẫn quay về hợp lệ theo Role và chống lỗ hổng Open Redirect qua Url.IsLocalUrl.
        /// </summary>
        private string ResolveSafeBackUrl(UserSessionModel currentUser, string returnUrl)
        {
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
            {
                return returnUrl;
            }

            if (currentUser != null && (currentUser.IsTeacher || currentUser.IsAdmin))
            {
                return Url.Action("Index", "TeacherDashboard");
            }

            return Url.Action("Index", "Exam");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _db?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}