using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Practices;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using System;
using System.Data.Entity;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;

namespace itexam_v2.Controllers
{
    [CustomAuth(UserRole.Student, UserRole.Teacher)]
    public class PracticeController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IPracticeWorkspaceService _practiceService;
        private readonly IPracticeGradingGrantService _gradingGrantService;
        private readonly GoogleDriveStorageProvider _cloudProvider;

        public PracticeController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            _authVerificationService = new AuthVerificationService(_db, _sessionHelper);
            _cloudProvider = new GoogleDriveStorageProvider();
            _practiceService = new PracticeWorkspaceService(_db, _cloudProvider);
            _gradingGrantService = new PracticeGradingGrantService(_db, _cloudProvider);
        }

        internal PracticeController(ISessionHelper sessionHelper, IPracticeGradingGrantService gradingGrantService,
            GoogleDriveStorageProvider cloudProvider)
        {
            _sessionHelper = sessionHelper;
            _gradingGrantService = gradingGrantService;
            _cloudProvider = cloudProvider;
        }

        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            if (currentUser?.Grade == null)
            {
                return RedirectToAction("CompleteProfile", "Account");
            }

            GradeLevel grade = currentUser.Grade.Value;
            int? studentSchoolId = currentUser.SchoolId;

            var myPractices = await AccessScopeService.PracticesOwnedByStudent(_db.StudentPractices.AsNoTracking(), currentUser.UserId)
                .OrderByDescending(p => p.CreatedAt)
                .ThenByDescending(p => p.Id)
                .ToListAsync();

            var topics = await AccessScopeService.PracticeTopicsInSchool(_db.PracticeTopics.AsNoTracking(), studentSchoolId)
                .Where(t => t.Grade == grade && t.IsPublished)
                .OrderByDescending(t => t.CreatedAt)
                .ToListAsync();

            ViewBag.MyPractices = myPractices;
            ViewBag.PendingClosures = await PracticeClosureIntent.PendingForStudentAsync(_db, currentUser);
            ViewBag.ReviewOnlyPractices = AccessScopeService.ReviewOnlyPractices(myPractices, topics);
            return View(topics);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher)]
        public async Task<JsonResult> GradePractice(int? practiceId, string score, string teacherFeedback)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.GradePracticeAsync(practiceId, score, teacherFeedback, currentUser);
            return Json(result);
        }

        // Manual Workspace Grade v1: all three endpoints POST/CSRF and fresh
        // session + scoped teacher authority. No receipt/opaque token in URL.
        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> GradeContext(int practiceId)
        {
            Response.Cache.SetNoStore();Response.Cache.SetCacheability(HttpCacheability.NoCache);
            var actor=await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck:true,requireCompletedProfile:true);
            if(!actor.IsSuccess)return Json(model_Result<object>.SessionFail(actor.VerifyStatus,actor.Message));
            var mode=await PracticeGradeActivation.ModeAsync(_db);
            if(mode==GradeAdmissionMode.Legacy)return Json(model_Result<object>.Success(new {Mode="Legacy"}));
            if(mode!=GradeAdmissionMode.Enabled&&mode!=GradeAdmissionMode.Paused)
                return Json(model_Result<object>.Fail(PracticeGradeTransport.Unavailable));
            try
            {
                var admission=await PracticeGradeIntent.ReadAdmissionAsync(PracticeDrawingUploadOutbox.OpenLike(_db),practiceId,actor.Data);
                return Json(admission==null?model_Result<object>.Fail(PracticeGradePolicy.ScopeMessage):
                    model_Result<object>.Success(PracticeGradeTransport.ContextData(admission,mode)));
            }
            catch(Exception ex)
            {
                SafeErrors.Report(ex,"Practice.GradeContext");
                return Json(model_Result<object>.Fail(PracticeGradeTransport.Unavailable));
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> GradePracticeIntent(int practiceId,Guid requestId,string contextToken,string score,string teacherFeedback)
        {
            Response.Cache.SetNoStore();Response.Cache.SetCacheability(HttpCacheability.NoCache);
            var actor=await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck:true,requireCompletedProfile:true);
            if(!actor.IsSuccess)return Json(model_Result<object>.SessionFail(actor.VerifyStatus,actor.Message));
            var mode=await PracticeGradeActivation.ModeAsync(_db);
            if((mode!=GradeAdmissionMode.Enabled&&mode!=GradeAdmissionMode.Paused)||
                (score?.Length??0)>128||(teacherFeedback?.Length??0)>2048||
                !PracticeGradeToken.TryRead(contextToken,actor.Data,practiceId,requestId,out var ticket))
                return Json(model_Result<object>.Fail(PracticeGradeTransport.Unavailable));
            var receipt=await PracticeGradeIntent.AcceptAsync(PracticeDrawingUploadOutbox.OpenLike(_db),ticket.Context,
                ticket.Nonce,score,teacherFeedback,actor.Data,admissionExpiresUtc:ticket.ExpiresAtUtc,
                allowNew:ticket.Admission&&mode==GradeAdmissionMode.Enabled,requireRuntimeGate:true,admissionIssuedUtc:ticket.IssuedAtUtc);
            if(receipt.Status==PracticeGradeReceiptStatus.Pending)PracticeDriveQueueWorker.Wake();
            return Json(receipt.IsSuccess?model_Result<object>.Success(PracticeGradeTransport.ReceiptData(receipt),receipt.Message):
                model_Result<object>.Fail(receipt.Message,PracticeGradeTransport.ReceiptData(receipt)));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> GradeReceipt(int practiceId,Guid requestId,string contextToken)
        {
            Response.Cache.SetNoStore();Response.Cache.SetCacheability(HttpCacheability.NoCache);
            var actor=await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck:true,requireCompletedProfile:true);
            if(!actor.IsSuccess)return Json(model_Result<object>.SessionFail(actor.VerifyStatus,actor.Message));
            var mode=await PracticeGradeActivation.ModeAsync(_db);
            if((mode!=GradeAdmissionMode.Enabled&&mode!=GradeAdmissionMode.Paused)||
                !PracticeGradeToken.TryRead(contextToken,actor.Data,practiceId,requestId,out var ticket))
                return Json(model_Result<object>.Fail(PracticeGradeTransport.Unavailable));
            try
            {
                var receipt=await PracticeGradeIntent.ReadReceiptAsync(PracticeDrawingUploadOutbox.OpenLike(_db),ticket,actor.Data);
                if(receipt==null)return Json(model_Result<object>.Fail(PracticeGradePolicy.ScopeMessage));
                return Json(receipt.IsSuccess?model_Result<object>.Success(PracticeGradeTransport.ReceiptData(receipt),receipt.Message):
                    model_Result<object>.Fail(receipt.Message,PracticeGradeTransport.ReceiptData(receipt)));
            }
            catch(Exception ex)
            {
                SafeErrors.Report(ex,"Practice.GradeReceipt");
                return Json(model_Result<object>.Fail(PracticeGradeTransport.Unavailable));
            }
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> OpenWorkspace(int topicId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: true);
            if (!verifySession.IsSuccess)
            {
                return RedirectToAction("Login", "Account");
            }

            var result = await _practiceService.StartOrResumePracticeAsync(topicId, verifySession.Data);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            Response.Cache.SetNoStore();
            return RedirectToAction(nameof(Workspace), new { topicId });
        }


        [ActionName(nameof(OpenWorkspace))]
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Head)]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public ActionResult OpenWorkspaceWrongVerb()
        {
            Response.Cache.SetNoStore();
            Response.TrySkipIisCustomErrors = true;
            Response.AppendHeader("Allow", "POST");
            return new HttpStatusCodeResult(405);
        }

        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> Workspace(int topicId)
        {
            Response.Cache.SetNoStore();
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.GetOpenedWorkspaceAsync(topicId, currentUser);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            if (result.Data.IsPreparingFile || result.Message == PracticeDriveQueue.PreparingMessage)
                return View("WorkspacePreparing", result.Data);

            ViewBag.HasDrawing = result.Data.AppType == WorkspaceAppType.DrawIO && await _practiceService.HasDrawingAsync(result.Data.Id);
            return View(result.Data);
        }

        /// <summary>
        /// Trạng thái tệp Google của bài thực hành đang chờ hàng đợi Drive tạo: Data = true khi tệp đã sẵn sàng.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<JsonResult> FileStatus(int practiceId)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            var result = await _practiceService.GetPracticeFileStatusAsync(practiceId, _sessionHelper.GetCurrentSession());
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        /// <summary>
        /// Nhận ảnh PNG (có kèm dữ liệu sơ đồ) học sinh xuất từ draw.io cho bài thực hành vẽ sơ đồ.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> UploadDrawing(int practiceId, HttpPostedFileBase image, Guid? requestId = null)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<bool>.Fail("Mã lưu ảnh không hợp lệ."));
            if (image == null || image.ContentLength <= 0 || image.ContentLength > ExamPracticeRules.MaxImageBytes)
            {
                return Json(model_Result<bool>.Fail("Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB)."));
            }

            byte[] content;
            using (var buffer = new MemoryStream())
            {
                await image.InputStream.CopyToAsync(buffer);
                content = buffer.ToArray();
            }

            return Json(await _practiceService.UploadDrawingAsync(practiceId, content, _sessionHelper.GetCurrentSession(), requestId));
        }

        /// <summary>
        /// Ảnh sơ đồ draw.io đã nộp, chỉ học sinh sở hữu hoặc giáo viên phụ trách lớp mới xem được.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> DrawingImage(int id)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            var result = await _practiceService.GetDrawingAsync(id, _sessionHelper.GetCurrentSession());
            return result.IsSuccess ? (ActionResult)File(result.Data.Content, "image/png") : HttpNotFound();
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CloseSession(int practiceId, bool markAsSubmitted = true, Guid? openedToken = null,
            Guid? requestId = null)
        {
            if (!ModelState.IsValid) return Json(model_Result<bool>.Fail("Mã đóng bài không hợp lệ."));
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.CloseAndDowngradePracticeAsync(practiceId, currentUser, markAsSubmitted, openedToken, requestId);
            return Json(result);
        }

        // Read-only list exposes the exact pending nonce only to its current authorized
        // student actor. Retry is POST with antiforgery, never implicit GET mutation.
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> RetryCloseSession(int practiceId, bool markAsSubmitted, Guid requestId, Guid? openedToken = null)
        {
            if (!ModelState.IsValid || requestId == Guid.Empty)
            {
                TempData["ClosureNotice"] = "Mã đóng bài không hợp lệ.";
                return RedirectToAction("Index");
            }
            var result = await _practiceService.CloseAndDowngradePracticeAsync(practiceId,
                _sessionHelper.GetCurrentSession(), markAsSubmitted, openedToken, requestId);
            TempData["ClosureNotice"] = result.Message;
            return RedirectToAction("Index");
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> Review(int id, string returnUrl = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            string safeBackUrl = ResolveSafeBackUrl(currentUser, returnUrl);

            var result = await _practiceService.GetPracticeForReviewAsync(id, currentUser);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return Redirect(safeBackUrl);
            }

            ViewBag.HasDrawing = result.Data.AppType == WorkspaceAppType.DrawIO && await _practiceService.HasDrawingAsync(result.Data.Id);
            ViewBag.BackUrl = safeBackUrl;
            ViewBag.BackButtonText = (currentUser != null && (currentUser.IsTeacher || currentUser.IsAdmin))
                ? "Quay lại Bàn làm việc GV"
                : "Quay lại danh sách";

            if (CanAutoOpenOriginal(result.Data, currentUser))
            {
                var original = await _gradingGrantService.GetOriginalPracticeAsync(id, currentUser);
                ViewBag.IsOriginalPreview = true;
                ViewBag.HasGoogleLink = original.IsSuccess && original.Data.HasGoogleLink;
                ViewBag.OriginalPreviewError = original.IsSuccess ? null : original.Message;
                if (original.IsSuccess && original.Data.HasGoogleLink && PracticeOriginalPreview.CanOpenInGoogle(original.Data.Practice.AppType))
                    ViewBag.HasOriginalLinkReader = await CheckOriginalLinkReaderAsync(original.Data.Practice);
            }

            return View(result.Data);
        }

        internal static bool CanAutoOpenOriginal(StudentPractice practice, UserSessionModel user) =>
            user?.IsTeacher == true && practice.UsesPrivateStorage &&
            PracticeOriginalPreview.GetExportMimeType(practice.AppType, pdf: false) != null &&
            PracticeGradingGrantService.IsSubmittedAndLockedPractice(practice);

        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> ReviewFile(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            if (currentUser?.IsTeacher == true)
            {
                var review = await _practiceService.GetPracticeForReviewAsync(id, currentUser);
                if (!review.IsSuccess)
                {
                    return HttpNotFound();
                }

                if (ReviewPdfRequiresOriginalAccess(review.Data))
                {
                    return await OriginalFileContent(id, pdf: true);
                }
            }

            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            try
            {
                var result = await _practiceService.ExportPracticePdfAsync(id, currentUser);
                return result.IsSuccess ? (ActionResult)File(result.Data, "application/pdf") : HttpNotFound();
            }
            catch (Exception ex) when (DriveBusyException.IsBusy(ex))
            {
                return GoogleBusyResponse();
            }
            catch (IOException)
            {
                return new HttpStatusCodeResult(502, "Unable to preview this practice file.");
            }
        }

        internal static bool ReviewPdfRequiresOriginalAccess(StudentPractice practice) =>
            practice.UsesPrivateStorage && practice.Status != PracticeStatus.InProgress;

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> OpenOriginalFile(int? id, bool raw = false, string returnUrl = null)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            if (!id.HasValue)
            {
                return HttpNotFound();
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var access = await _gradingGrantService.GetOriginalPracticeAsync(id.Value, currentUser);
            if (!access.IsSuccess)
            {
                TempData["ErrorMessage"] = access.Message;
                return RedirectToAction("Review", new { id, returnUrl });
            }

            bool canOpenInGoogle = access.Data.HasGoogleLink && PracticeOriginalPreview.CanOpenInGoogle(access.Data.Practice.AppType);
            bool? hasLinkReader = canOpenInGoogle ? await CheckOriginalLinkReaderAsync(access.Data.Practice) : (bool?)null;
            if (raw && access.Data.HasGoogleLink)
            {
                if (!PracticeOriginalPreview.CanOpenInGoogle(access.Data.Practice.AppType))
                {
                    return HttpNotFound();
                }

                if (hasLinkReader == true)
                {
                    return Redirect(PracticeGradingGrantService.BuildViewOnlyUrl(access.Data.Practice.AppType, access.Data.Practice.CloudFileId));
                }
            }

            ViewBag.IsOriginalPreview = true;
            ViewBag.HasGoogleLink = access.Data.HasGoogleLink;
            ViewBag.HasOriginalLinkReader = hasLinkReader;
            ViewBag.BackUrl = ResolveSafeBackUrl(currentUser, returnUrl);
            return View("Review", access.Data.Practice);
        }

        private async Task<bool?> CheckOriginalLinkReaderAsync(StudentPractice practice)
        {
            try
            {
                return await _cloudProvider.HasLockedPracticeLinkReaderAsync(practice.CloudFileId, practice.PermissionId);
            }
            catch (Exception ex) when (DriveBusyException.IsBusy(ex) || ex is IOException || ex is InvalidOperationException ||
                ex is ArgumentException || ex is Google.GoogleApiException || ex is System.Configuration.ConfigurationErrorsException ||
                ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("Practice Google link check failed: practice={0}, exception={1}",
                    practice.Id, ex.GetType().Name);
                return null;
            }
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> OriginalFileContent(int? id, bool pdf = false)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            if (!id.HasValue)
            {
                return HttpNotFound();
            }

            var access = await _gradingGrantService.GetOriginalPracticeAsync(id.Value, _sessionHelper.GetCurrentSession());
            if (!access.IsSuccess || !access.Data.HasGoogleLink)
            {
                return HttpNotFound();
            }

            var practice = access.Data.Practice;
            string mimeType = PracticeOriginalPreview.GetExportMimeType(practice.AppType, pdf);
            if (mimeType == null)
            {
                return HttpNotFound();
            }

            string stage = "export";
            try
            {
                var source = await _cloudProvider.ExportLockedPracticeAsync(practice.CloudFileId, practice.PermissionId, mimeType);
                if (mimeType == PracticeOriginalPreview.PdfMimeType)
                {
                    return File(source, mimeType);
                }

                using (source)
                {
                    stage = "render";
                    string html = PracticeOriginalPreview.RenderArchive(source);
                    Response.AppendHeader("Content-Security-Policy",
                        "sandbox; frame-ancestors 'self'; " + PracticeOriginalPreview.ContentPolicy);
                    return Content(html, "text/html", Encoding.UTF8);
                }
            }
            catch (Exception ex) when (DriveBusyException.IsBusy(ex))
            {
                return GoogleBusyResponse();
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                ex is ArgumentException || ex is InvalidOperationException || ex is Google.GoogleApiException ||
                ex is System.Configuration.ConfigurationErrorsException)
            {
                var upstream = ex as Google.GoogleApiException ?? ex.InnerException as Google.GoogleApiException;
                System.Diagnostics.Trace.TraceWarning(
                    "Original practice preview failed: practice={0}, type={1}, stage={2}, exception={3}, upstream HTTP={4}",
                    id.Value, mimeType, stage, ex.GetType().Name, (int?)upstream?.HttpStatusCode);
                Response.StatusCode = 502;
                Response.TrySkipIisCustomErrors = true;
                return Content(
                    "Không thể tải bản xem. Hãy tải lại trang hoặc chọn PDF dự phòng.",
                    "text/plain", Encoding.UTF8);
            }
        }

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

            return Url.Action("Index", "Practice");
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> Manage()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var scope = new AccessScopeService(_db);
            var subjectIds = scope.GetTeachingSubjectIds(currentUser);
            int primary = scope.GetEffectiveTeacherSubjectId(currentUser);
            ViewBag.TeachingSubjects = await _db.Subjects.AsNoTracking().Where(s => subjectIds.Contains(s.Id))
                .OrderByDescending(s => s.Id == primary).ThenBy(s => s.SubjectName)
                .Select(s => new SelectListItem { Value = s.Id.ToString(), Text = s.SubjectName }).ToListAsync();
            if (currentUser.IsAdmin && !currentUser.SchoolId.HasValue)
            {
                ViewBag.SchoolOptions = await _db.Schools.AsNoTracking()
                    .OrderBy(s => s.SchoolName)
                    .Select(s => new SelectListItem { Value = s.Id.ToString(), Text = s.SchoolName })
                    .ToListAsync();
            }

            var initialResult = await _practiceService.GetPracticeTopicsForManageAsync(new PracticeTopicFilterInputModel(), currentUser);
            var list = initialResult.IsSuccess
                ? initialResult.Data
                : new System.Collections.Generic.List<PracticeTopicListItemViewModel>();

            return View(list);
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> FilterTopics(PracticeTopicFilterInputModel filter)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.GetPracticeTopicsForManageAsync(filter, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> GetTopicDetail(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.GetPracticeTopicDetailAsync(id, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher)]
        public async Task<JsonResult> SaveTopic(PracticeTopicUpsertViewModel model, HttpPostedFileBase instructionFile, HttpPostedFileBase templateFile)
        {
            if (!ModelState.IsValid)
            {
                string firstError = "Dữ liệu nhập chưa hợp lệ. Vui lòng kiểm tra lại.";
                foreach (var state in ModelState.Values)
                {
                    if (state.Errors.Count > 0)
                    {
                        firstError = state.Errors[0].ErrorMessage;
                        break;
                    }
                }
                return Json(model_Result<int>.Fail(firstError));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            if (instructionFile != null && instructionFile.ContentLength > PracticeInstructionUpload.MaxBytes)
                return Json(model_Result<int>.Fail("Tệp đề bài không được vượt quá 20 MB."));

            if (templateFile != null && templateFile.ContentLength > PracticeInstructionUpload.MaxBytes)
                return Json(model_Result<int>.Fail(PracticeTemplateFiles.TooLarge));

            var result = await _practiceService.SavePracticeTopicAsync(model, currentUser, instructionFile?.InputStream,
                instructionFile?.FileName, templateFile?.InputStream, templateFile?.FileName);
            return Json(result);
        }

        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> InstructionFileContent(int id)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            Response.AppendHeader("Content-Security-Policy", "frame-ancestors 'self'");
            try
            {
                var pdf = await _practiceService.OpenInstructionPdfAsync(id, _sessionHelper.GetCurrentSession());
                return pdf == null ? (ActionResult)HttpNotFound() : File(pdf, PracticeInstructionUpload.PdfMimeType);
            }
            catch (Exception ex) when (DriveBusyException.IsBusy(ex))
            {
                return GoogleBusyResponse();
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return HttpNotFound();
            }
            catch (Exception ex) when (PracticeWorkspaceService.IsInstructionStorageError(ex))
            {
                Trace.TraceWarning("Không mở được tệp đề thực hành ({0}).", ex.GetType().Name);
                return new HttpStatusCodeResult(502);
            }
        }

        private ActionResult GoogleBusyResponse()
        {
            Response.StatusCode = 503;
            Response.TrySkipIisCustomErrors = true;
            return Content(DriveBusyException.UserMessage, "text/plain", Encoding.UTF8);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [CustomAuth(UserRole.Teacher)]
        public async Task<JsonResult> DeleteTopic(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _practiceService.DeletePracticeTopicAsync(id, currentUser);
            return Json(result);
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