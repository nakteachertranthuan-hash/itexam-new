using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Lessons;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller điều phối phân hệ Học tập lý thuyết HTML theo chuẩn Thin Controller.
    /// </summary>
    [CustomAuth(UserRole.Student, UserRole.Teacher, UserRole.Admin)]
    public class LessonController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly ILessonService _lessonService;

        public LessonController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerifyService = new AuthVerificationService(_db, _sessionHelper);
            _lessonService = new LessonService(_db, authVerifyService);
        }

        /// <summary>
        /// Danh sách các bài học theo Khối lớp của học sinh.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student)]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _lessonService.GetLessonsForStudentAsync(currentUser);

            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
            }

            return View(result.Data);
        }

        /// <summary>
        /// Xem nội dung chi tiết bài giảng HTML và tự động ghi nhận tiến độ đang học.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, UserRole.Admin)]
        public async Task<ActionResult> Study(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _lessonService.GetLessonDetailAndTrackAsync(id, currentUser);

            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction("Index");
            }

            return View(result.Data);
        }
        /// <summary>
        /// Trang quản lý và biên soạn bài giảng HTML dành cho Giáo viên và Admin.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Teacher, UserRole.Admin)]
        public async Task<ActionResult> Manage()
        {
            var lessons = _db.Lessons.AsNoTracking().AsQueryable();
            var currentUser = _sessionHelper.GetCurrentSession();
            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue)
            {
                lessons = lessons.Where(l => l.SchoolId == null || l.SchoolId == adminSchoolId);
            }

            var allLessons = await lessons
                .OrderBy(l => l.Grade)
                .ThenBy(l => l.OrderIndex)
                .ToListAsync();

            ViewBag.EditableLessonIds = new HashSet<int>(
                allLessons.Where(l => LessonService.CanEditLesson(currentUser, l.SchoolId)).Select(l => l.Id));
            return View(allLessons);
        }
        /// <summary>
        /// Học sinh đánh dấu đã hoàn thành bài học (gọi qua AJAX).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CompleteLesson(int lessonId)
        {
            var result = await _lessonService.MarkLessonCompletedAsync(lessonId);
            return Json(result);
        }

        /// <summary>
        /// Giáo viên hoặc Admin lưu bài giảng HTML mới/chỉnh sửa.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Teacher, UserRole.Admin, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveLesson(LessonUpsertViewModel model)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<int>.Fail("Dữ liệu bài học chưa hợp lệ. Vui lòng kiểm tra lại các trường bắt buộc."));
            }

            var result = await _lessonService.SaveLessonByTeacherAsync(model);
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