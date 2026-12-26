using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions;

namespace itexam_v2.Controllers
{
    [CustomAuth(UserRole.Teacher)]
    public class TeacherExamController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly ITeacherExamManageService _teacherExamService;
        private readonly IExamWorkflowService _examWorkflowService;
        private readonly IQuestionWordImportService _wordImportService;
        private readonly IQuestionIssueReportService _issueReportService;

        public TeacherExamController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerifyService = new AuthVerificationService(_db, _sessionHelper);
            var strategyFactory = new QuestionStrategyFactory();
            var drive = new GoogleDriveStorageProvider();
            var practiceService = new ExamPracticeService(_db, authVerifyService, drive);
            _teacherExamService = new TeacherExamManageService(_db, authVerifyService, strategyFactory,
                practiceService: practiceService, practiceStorage: drive);
            _examWorkflowService = new ExamWorkflowService(_db, authVerifyService, strategyFactory,
                practiceService: practiceService);
            _wordImportService = new QuestionWordImportService(_db, authVerifyService, strategyFactory);
            _issueReportService = new QuestionIssueReportService(_db);
        }

        [HttpGet]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            if (AccessScopeService.IsSystemAdmin(currentUser))
            {
                ViewBag.ExamSchools = await _db.Schools.AsNoTracking().Where(s => s.IsActive)
                    .OrderBy(s => s.SchoolName).Select(s => new SelectListItem
                    {
                        Value = s.Id.ToString(),
                        Text = s.SchoolName
                    }).ToListAsync();
            }
            var subjects = _db.Subjects.AsNoTracking().AsQueryable();
            int primary = 0;
            if (currentUser?.IsTeacher == true)
            {
                var scope = new AccessScopeService(_db);
                var subjectIds = scope.GetTeachingSubjectIds(currentUser);
                subjects = subjects.Where(s => subjectIds.Contains(s.Id));
                primary = scope.GetEffectiveTeacherSubjectId(currentUser);
            }
            ViewBag.QuestionSubjects = await subjects.OrderByDescending(s => s.Id == primary).ThenBy(s => s.SubjectName)
                .Select(s => new SelectListItem { Value = s.Id.ToString(), Text = s.SubjectName }).ToListAsync();
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewSchoolAssignment(string csv)
        {
            var user = _sessionHelper.GetCurrentSession();
            if (!AccessScopeService.IsSystemAdmin(user))
                return Json(model_Result<int>.Fail("Chỉ quản trị viên hệ thống được gán trường cho đề kiểm tra."));

            string key = "ExamSchoolAssignment:" + user.UserId;
            Session.Remove(key);
            Session.Remove(key + ":Token");
            var result = await _teacherExamService.PreviewSchoolAssignmentAsync(csv);
            if (!result.IsSuccess) return Json(result);

            string token = Guid.NewGuid().ToString("N");
            Session[key] = result.Data;
            Session[key + ":Token"] = token;
            return Json(new { result.IsSuccess, result.Data, Token = token });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ApplySchoolAssignment(string token)
        {
            var user = _sessionHelper.GetCurrentSession();
            if (!AccessScopeService.IsSystemAdmin(user))
                return Json(model_Result<int>.Fail("Chỉ quản trị viên hệ thống được gán trường cho đề kiểm tra."));

            string key = "ExamSchoolAssignment:" + user.UserId;
            var rows = Session[key] as List<ExamSchoolMappingRow>;
            if (rows == null || string.IsNullOrEmpty(token) || (string)Session[key + ":Token"] != token)
                return Json(model_Result<int>.Fail("Bản xem trước không còn hiệu lực. Vui lòng xem trước lại."));

            Session.Remove(key);
            Session.Remove(key + ":Token");
            return Json(await _teacherExamService.ApplySchoolAssignmentAsync(rows));
        }

        [HttpGet]
        public async Task<JsonResult> FilterQuestions(QuestionFilterInputModel filter)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetQuestionBankAsync(filter, currentUser);
            var json = Json(result, JsonRequestBehavior.AllowGet);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveQuestion(QuestionUpsertViewModel model, HttpPostedFileBase templateFile)
        {
            if (!ModelState.IsValid)
            {
                string firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault() ?? "Dữ liệu câu hỏi không hợp lệ.";

                return Json(model_Result<int>.Fail(firstError));
            }

            if (templateFile != null && templateFile.ContentLength > PracticeInstructionUpload.MaxBytes)
                return Json(model_Result<int>.Fail(PracticeTemplateFiles.TooLarge));

            var result = await _teacherExamService.SaveQuestionAsync(model, templateFile?.InputStream, templateFile?.FileName);
            return Json(result);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveExam(ExamUpsertViewModel model)
        {
            if (!ModelState.IsValid)
            {
                string firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault() ?? "Thông tin đề kiểm tra chưa hợp lệ.";

                return Json(model_Result<int>.Fail(firstError));
            }

            var result = await _teacherExamService.SaveExamWithQuestionsAsync(model);
            return Json(result);
        }

        [HttpGet]
        public async Task<JsonResult> GetQuestionDetail(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetQuestionDetailAsync(id, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> FilterExams()
        {
            // A search term may be a room code. Do not bind from MVC's merged
            // form/query value providers, echo user input or allow query filters.
            Response.Cache.SetNoStore();
            if (Request.Unvalidated.QueryString.Count != 0 ||
                !TryReadExamFilterForm(Request.Unvalidated.Form, out var filter))
            {
                Response.StatusCode = 400;
                Response.TrySkipIisCustomErrors = true;
                return Json(model_Result<object>.Fail("Bộ lọc không hợp lệ."));
            }
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetTeacherExamsAsync(filter, currentUser);
            return Json(result);
        }

        internal static bool TryReadExamFilterForm(NameValueCollection form, out ExamFilterInputModel filter)
        {
            filter = null;
            if (form == null) return false;
            foreach (string field in new[] { "Grade", "IsPublished", "Keyword" })
                if ((form.GetValues(field)?.Length ?? 0) > 1) return false;
            GradeLevel? grade = null;
            bool? published = null;
            if (!string.IsNullOrWhiteSpace(form["Grade"]))
            {
                if (!Enum.TryParse(form["Grade"], true, out GradeLevel parsed) || !Enum.IsDefined(typeof(GradeLevel), parsed))
                    return false;
                grade = parsed;
            }
            if (!string.IsNullOrWhiteSpace(form["IsPublished"]))
            {
                if (!bool.TryParse(form["IsPublished"], out var parsed))
                    return false;
                published = parsed;
            }
            string keyword = form["Keyword"];
            if (keyword != null && keyword.Length > 1024) return false;
            filter = new ExamFilterInputModel { Grade = grade, IsPublished = published, Keyword = keyword };
            return true;
        }


        [ActionName(nameof(FilterExams))]
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Head)]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public ActionResult FilterExamsWrongVerb()
        {
            Response.Cache.SetNoStore();
            Response.TrySkipIisCustomErrors = true;
            Response.AppendHeader("Allow", "POST");
            return new HttpStatusCodeResult(405);
        }

        [HttpGet]
        public async Task<JsonResult> GetExamDetail(int id)
        {
            Response.Cache.SetNoStore();
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetExamDetailForEditAsync(id, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CopyExamQuestions(int examId)
        {
            var result = await _teacherExamService.CopyExamQuestionsAsync(examId);
            return Json(result);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DeleteExam(int examId)
        {
            return Json(await _teacherExamService.DeleteExamAsync(examId));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ToggleExamStatus(int examId)
        {
            var result = await _teacherExamService.ToggleExamPublishStatusAsync(examId);
            return Json(result);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> UpdateAccessCode(int examId, string accessCode)
        {
            var result = await _teacherExamService.UpdateExamAccessCodeAsync(examId, accessCode);
            return Json(result);
        }

        [HttpGet]
        public ActionResult DownloadImportQuestionsTemplate()
        {
            byte[] bytes = _wordImportService.BuildTemplate();
            return File(bytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "Mau_nhap_cau_hoi_Word.docx");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewImportQuestions(
            HttpPostedFileBase file,
            QuestionDifficulty? difficulty,
            QuestionScoringRule? scoringRule)
        {
            var res = await _wordImportService.PreviewAsync(
                file?.InputStream,
                file?.FileName,
                difficulty ?? QuestionDifficulty.Medium,
                scoringRule ?? QuestionScoringRule.AllOrNothing);
            var json = Json(res);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ExecuteImportQuestions(
            HttpPostedFileBase file,
            GradeLevel? grade,
            QuestionDifficulty? difficulty,
            QuestionScoringRule? scoringRule,
            int? subjectId)
        {
            var res = await _wordImportService.ExecuteAsync(
                file?.InputStream,
                file?.FileName,
                grade,
                difficulty ?? QuestionDifficulty.Medium,
                scoringRule ?? QuestionScoringRule.AllOrNothing,
                subjectId);
            var json = Json(res);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> PreviewExam(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _examWorkflowService.BuildExamPreviewForTeacherAsync(id, currentUser);
            if (!result.IsSuccess || result.Data == null)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            return View("~/Views/Exam/TakeExam.cshtml", result.Data);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> GradePreview(itexam_v2.Models.Exams.TeacherPreviewGradeInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<itexam_v2.Models.Exams.TeacherPreviewGradeResultViewModel>.Fail("Dữ liệu chấm thử không hợp lệ."));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _examWorkflowService.GradeExamPreviewAsync(input, currentUser);
            var json = Json(result);
            json.MaxJsonLength = int.MaxValue;
            return json;
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<JsonResult> GetQuestionIssueReports(QuestionIssueStatus? status = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _issueReportService.GetReportsForTeacherAsync(currentUser, status);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> UpdateQuestionIssueStatus(itexam_v2.Models.Exams.UpdateQuestionIssueStatusInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<itexam_v2.Models.Exams.QuestionIssueReportItemViewModel>.Fail("Dữ liệu cập nhật trạng thái báo lỗi không hợp lệ."));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _issueReportService.UpdateReportStatusAsync(input, currentUser);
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