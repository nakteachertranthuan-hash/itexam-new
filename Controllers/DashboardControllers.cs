using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Admin;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;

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
        private readonly IActivationReissueService _reissueService;

        public TeacherDashboardController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerify = new AuthVerificationService(_db, _sessionHelper);
            var cloudProvider = new GoogleDriveStorageProvider();
            _dashboardService = new DashboardService(_db, authVerify, cloudProvider);
            _examService = new ExamWorkflowService(_db, authVerify, new QuestionStrategyFactory(),
                practiceService: new ExamPracticeService(_db, authVerify, cloudProvider));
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