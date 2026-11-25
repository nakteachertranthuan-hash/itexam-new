using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller điều phối hoạt động làm bài kiểm tra của Học sinh và xem kết quả theo chuẩn Thin Controller.
    /// </summary>
    [CustomAuth(UserRole.Student, UserRole.Teacher, UserRole.Admin)]
    public class ExamController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IExamWorkflowService _examService;

        public ExamController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerifyService = new AuthVerificationService(_db, _sessionHelper);
            var questionStrategyFactory = new QuestionStrategyFactory();
            _examService = new ExamWorkflowService(_db, authVerifyService, questionStrategyFactory);
        }

        /// <summary>
        /// Trang danh sách các bài kiểm tra dành cho Khối (Grade) của học sinh đang đăng nhập.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _examService.GetAvailableExamsForStudentAsync(currentUser);

            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
            }

            return View(result.Data);
        }

        /// <summary>
        /// Trang làm bài kiểm tra (Tự động khởi tạo lượt mới hoặc khôi phục lượt đang làm dở).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<ActionResult> TakeExam(int id, string accessCode = null, bool resumeOnly = false)
        {
            var result = await _examService.StartOrResumeAttemptAsync(id, accessCode, resumeOnly);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            if (result.Data.IsFinalized)
            {
                return RedirectToAction("Result", new { id = result.Data.AttemptId });
            }

            return View(result.Data);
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

            var result = await _examService.SaveSingleAnswerAsync(input);
            return Json(result);
        }

        /// <summary>
        /// API nộp bài kiểm tra và chấm điểm tự động (AJAX).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SubmitExam(SubmitExamInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<object>.Fail("Dữ liệu nộp bài không hợp lệ."));
            }

            var result = await _examService.SubmitAndGradeExamAsync(input);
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
        /// Trang xem điểm và lời giải chi tiết sau khi nộp bài (Hỗ trợ cả Học sinh và Giáo viên/Admin).
        /// Tự động xác định đường dẫn quay lại an toàn dựa trên vai trò người dùng.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, UserRole.Admin, VerifyWithDatabase = true)]
        public async Task<ActionResult> Result(int id, string returnUrl = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            string safeBackUrl = ResolveSafeBackUrl(currentUser, returnUrl);

            var result = await _examService.GetAttemptResultAsync(id, currentUser);
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return Redirect(safeBackUrl);
            }

            ViewBag.BackUrl = safeBackUrl;
            ViewBag.BackButtonText = !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? "Quay lại"
                : (currentUser != null && (currentUser.IsTeacher || currentUser.IsAdmin))
                    ? "Quay lại Bàn làm việc GV"
                    : "Về danh sách đề kiểm tra";

            return View(result.Data);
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