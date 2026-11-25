using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;

namespace itexam_v2.Controllers
{
    [CustomAuth(UserRole.Teacher, UserRole.Admin)]
    public class TeacherExamController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly ITeacherExamManageService _teacherExamService;

        public TeacherExamController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerifyService = new AuthVerificationService(_db, _sessionHelper);
            var strategyFactory = new QuestionStrategyFactory();
            _teacherExamService = new TeacherExamManageService(_db, authVerifyService, strategyFactory);
        }

        [HttpGet]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var examQuery = _db.Exams.AsNoTracking().AsQueryable();

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue)
            {
                examQuery = examQuery.Where(e => e.SchoolId == null || e.SchoolId == adminSchoolId);
            }
            else if (currentUser != null && !currentUser.IsAdmin)
            {
                int subjectId = (currentUser.SubjectId.HasValue && currentUser.SubjectId.Value > 0)
                    ? currentUser.SubjectId.Value
                    : 1;
                int? schoolId = currentUser.SchoolId;
                examQuery = examQuery.Where(e => e.SubjectId == subjectId
                                                 && (e.SchoolId == null || e.SchoolId == schoolId));
            }

            ViewBag.ExistingExams = await examQuery
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new
                {
                    e.Id,
                    e.Title,
                    e.Grade,
                    e.DurationMinutes,
                    e.MaxAttempts,
                    e.IsPublished,
                    QuestionCount = e.ExamQuestions.Count(eq => !adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId),
                    AttemptCount = e.ExamAttempts.Count(a => !adminSchoolId.HasValue || a.Student.SchoolId == adminSchoolId)
                })
                .ToListAsync();

            var initialBank = await _teacherExamService.GetQuestionBankAsync(new QuestionFilterInputModel(), currentUser);
            return View(initialBank.Data);
        }

        [HttpGet]
        public async Task<JsonResult> FilterQuestions(QuestionFilterInputModel filter)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetQuestionBankAsync(filter, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveQuestion(QuestionUpsertViewModel model)
        {
            if (!ModelState.IsValid)
            {
                string firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault() ?? "Dữ liệu câu hỏi không hợp lệ.";

                return Json(model_Result<int>.Fail(firstError));
            }

            var result = await _teacherExamService.SaveQuestionAsync(model);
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

        [HttpGet]
        public async Task<JsonResult> FilterExams(ExamFilterInputModel filter)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetTeacherExamsAsync(filter, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public async Task<JsonResult> GetExamDetail(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _teacherExamService.GetExamDetailForEditAsync(id, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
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