using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Lessons;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller điều phối phân hệ Học tập lý thuyết HTML theo chuẩn Thin Controller.
    /// </summary>
    [CustomAuth(UserRole.Student, UserRole.Teacher)]
    public class LessonController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly ILessonService _lessonService;
        private readonly IStudentLessonNoteService _noteService;

        public LessonController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var authVerifyService = new AuthVerificationService(_db, _sessionHelper);
            _lessonService = new LessonService(_db, authVerifyService);
            _noteService = new StudentLessonNoteService(_db);
        }

        /// <summary>
        /// Danh sách các bài học theo Khối lớp của học sinh.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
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
        /// Xem nội dung bài giảng không thay đổi tiến độ (GET an toàn khi tải lại).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> Study(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _lessonService.GetLessonDetailAsync(id, currentUser);

            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction(currentUser?.IsTeacher == true ? "Manage" : "Index");
            }

            if (result.Data.ContentType == LessonContentType.InteractiveHtml)
            {
                if (currentUser.IsTeacher)
                    return RedirectToAction(nameof(PreviewInteractive), new { id });

                var viewer = new InteractiveLessonViewerViewModel
                {
                    LessonId = id, Version = result.Data.InteractiveVersion.Value, Title = result.Data.Title,
                    Checkpoints = await new InteractiveCheckpointService(_db).ReadStatesAsync(
                        id, result.Data.InteractiveVersion.Value, currentUser.UserId)
                };
                IssueFrameToken(viewer, currentUser.UserId);
                result.Data.InteractiveViewer = viewer;
            }
            else if (result.Data.ContentType == LessonContentType.Video)
            {
                result.Data.VideoViewer = await new InteractiveCheckpointService(_db).ReadVideoViewerAsync(
                    id, result.Data.InteractiveVersion.Value, currentUser);
                if (result.Data.VideoViewer == null) return HttpNotFound();
                Response.AppendHeader("Content-Security-Policy", VideoLessonContent.StudyPolicy);
                Response.Cache.SetNoStore();
            }

            return View(result.Data);
        }
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> StudyStart(int id, string step = null)
        {
            var result = await _lessonService.GetLessonDetailAndTrackAsync(id, _sessionHelper.GetCurrentSession());
            if (!result.IsSuccess)
            {
                TempData["ErrorMessage"] = result.Message;
                return RedirectToAction(nameof(Index));
            }
            // Only these known in-page anchors are accepted; never redirect to user URLs.
            string fragment = step == "#step-theory" || step == "#step-practice" ||
                step == "#step-quiz" || step == "#lesson-notes" ? step : string.Empty;
            return Redirect(Url.Action(nameof(Study), new { id }) + fragment);
        }


        [ActionName(nameof(StudyStart))]
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Head)]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public ActionResult StudyStartWrongVerb()
        {
            Response.Cache.SetNoStore();
            Response.TrySkipIisCustomErrors = true;
            Response.AppendHeader("Allow", "POST");
            return new HttpStatusCodeResult(405);
        }

        /// <summary>
        /// Trang quản lý và biên soạn bài giảng HTML dành cho Giáo viên và Admin.
        /// </summary>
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
            var allLessons = await LessonScope.ForTeacher(_db.Lessons.AsNoTracking(), currentUser, subjectIds)
                .Include(l => l.PracticeTopic)
                .OrderBy(l => l.Grade)
                .ThenBy(l => l.OrderIndex)
                .ToListAsync();

            var practiceTopics = await LessonScope.SelectablePracticeTopics(_db.PracticeTopics.AsNoTracking(),
                    currentUser.SchoolId, subjectIds)
                .OrderBy(p => p.Grade)
                .ThenBy(p => p.Title)
                .Select(p => new LessonPracticeOptionViewModel
                {
                    Id = p.Id,
                    Grade = p.Grade,
                    Title = p.Title,
                    AppType = p.AppType
                })
                .ToListAsync();

            ViewBag.PracticeTopics = practiceTopics;
            ViewBag.InteractiveMaxBytes = InteractiveLessonContent.MaxBytes;
            ViewBag.EditableLessonIds = new HashSet<int>(
                allLessons.Select(l => l.Id));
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

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SubmitCheckpoint(SubmitCheckpointRequest request)
        {
            var student = CustomAuthAttribute.GetVerifiedStudentSession(HttpContext);
            if (student != null && request?.LessonId >= 0 &&
                !CheckpointRateLimit.Allow(student.UserId, request.LessonId.Value, DateTimeOffset.UtcNow))
            {
                Response.StatusCode = 429;
                Response.TrySkipIisCustomErrors = true;
                return Json(model_Result<SubmitCheckpointResult>.Fail("Em trả lời quá nhanh. Hãy thử lại sau một phút."));
            }
            return Json(await new InteractiveCheckpointService(_db).SubmitAsync(request, student));
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> MarkVideoEnded(VideoEndedRequest request)
        {
            var student = CustomAuthAttribute.GetVerifiedStudentSession(HttpContext);
            if (student != null && request?.LessonId >= 0 &&
                !CheckpointRateLimit.Allow(student.UserId, request.LessonId.Value, DateTimeOffset.UtcNow, "video-end"))
            {
                Response.StatusCode = 429;
                Response.TrySkipIisCustomErrors = true;
                return Json(model_Result<SubmitCheckpointResult>.Fail("Em thao tác quá nhanh. Hãy thử lại sau một phút."));
            }
            return Json(await new InteractiveCheckpointService(_db).MarkVideoEndedAsync(request, student));
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> CheckpointProgress(int id)
        {
            var teacher = _sessionHelper.GetCurrentSession();
            var preview = await _lessonService.GetInteractivePreviewAsync(id, teacher);
            if (preview == null)
                return HttpNotFound();
            var lesson = await _db.Lessons.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id);
            if (lesson == null)
                return HttpNotFound();
            var classes = AccessScopeService.ClassAssignmentsForTeacher(_db.TeacherClassAssignments.AsNoTracking(),
                teacher, includeArchivedClasses: false).Where(a => a.SubjectId == lesson.SubjectId)
                .Select(a => a.ClassId);
            var checkpoints = _db.LessonInteractiveCheckpoints.AsNoTracking()
                .Where(c => c.Package.LessonId == id && c.Package.Version == preview.Version);
            ViewBag.Title = "Tiến độ checkpoint · " + preview.Title;
            ViewBag.Version = preview.Version;
            ViewBag.Total = await checkpoints.CountAsync();
            var students = await _db.Users.AsNoTracking()
                .Where(u => u.Role == UserRole.Student && u.SchoolId == teacher.SchoolId && u.ClassId.HasValue &&
                    u.SchoolClass.Grade == lesson.Grade && classes.Contains(u.ClassId.Value))
                .OrderBy(u => u.SchoolClass.ClassName).ThenBy(u => u.FullName)
                .Select(u => new CheckpointStudentProgress
                {
                    Name = u.FullName, ClassName = u.SchoolClass.ClassName,
                    VerifiedCount = _db.StudentLessonCheckpoints.Count(s => s.StudentId == u.Id &&
                        checkpoints.Any(c => c.Id == s.CheckpointId)),
                    Completed = _db.StudentLessons.Any(l => l.StudentId == u.Id && l.LessonId == id &&
                        l.Status == LearningStatus.Completed)
                }).ToListAsync();
            return View(students);
        }

        /// <summary>
        /// Học sinh nộp bài kiểm tra cuối bài học ({Q1} / {Q2}).
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SubmitLessonQuiz(LessonQuizSubmitRequest request)
        {
            if (!ModelState.IsValid)
                return Json(model_Result<LessonQuizGradeResult>.Fail("Dữ liệu nộp bài kiểm tra không hợp lệ."));
            var result = await _lessonService.SubmitLessonQuizAsync(request);
            return Json(result);
        }

        /// <summary>
        /// Giáo viên hoặc Admin lưu bài giảng HTML mới/chỉnh sửa.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveLesson([ModelBinder(typeof(LessonUpsertModelBinder))] LessonUpsertViewModel model,
            HttpPostedFileBase interactiveFile = null)
        {
            if (model == null || !ModelState.IsValid)
            {
                return Json(model_Result<int>.Fail("Dữ liệu bài học chưa hợp lệ. Vui lòng kiểm tra lại các trường bắt buộc."));
            }

            LessonInteractivePackage upload = null;
            if (interactiveFile != null)
            {
                if (model.ContentType != LessonContentType.InteractiveHtml)
                    return Json(model_Result<int>.Fail("Chỉ bài học HTML tương tác mới nhận tệp HTML."));

                if (!InteractiveLessonContent.TryReadUpload(interactiveFile.InputStream, interactiveFile.FileName,
                    interactiveFile.ContentLength, out upload, out string error))
                    return Json(model_Result<int>.Fail(error));
            }

            var result = await _lessonService.SaveLessonByTeacherAsync(model, upload);
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> GetInteractiveCheckpoints(int lessonId)
        {
            Response.Cache.SetNoStore();
            var package = await _lessonService.GetInteractiveEditorPackageAsync(lessonId, _sessionHelper.GetCurrentSession());
            return Json(package == null ? null : new
            {
                package.Version,
                package.YouTubeVideoId,
                Checkpoints = package.Checkpoints.Select(c => new
                    { c.Key, c.Prompt, c.AnswerJson, c.IgnoreAnswerOrder, c.VideoTimeSeconds, c.VideoOptionsJson })
            });
        }

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> PreviewInteractive(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var preview = await _lessonService.GetInteractivePreviewAsync(id, currentUser);
            if (preview == null || preview.ContentType != LessonContentType.InteractiveHtml)
            {
                TempData["ErrorMessage"] = "Không tìm thấy bản HTML để xem trước. Hãy tải tệp lên và lưu bài học trước.";
                return RedirectToAction(nameof(Manage));
            }
            IssueFrameToken(preview, currentUser.UserId);
            return View(preview);
        }

        [HttpGet]
        [CustomAuth(UserRole.Student, UserRole.Teacher, VerifyWithDatabase = true)]
        public async Task<ActionResult> InteractiveFrame(int id, int version, string token)
        {
            Response.Cache.SetNoStore();
            var currentUser = _sessionHelper.GetCurrentSession();
            if (currentUser == null || !InteractiveLessonFrameToken.Current.IsValid(token, currentUser.UserId, id, version, DateTime.UtcNow))
                return HttpNotFound();

            var html = await _lessonService.GetInteractiveFrameAsync(id, version, currentUser);
            if (html == null)
                return HttpNotFound();

            Response.AppendHeader("Content-Security-Policy", InteractiveLessonContent.FramePolicy);
            Response.AppendHeader("X-Content-Type-Options", "nosniff");
            Response.AppendHeader("Referrer-Policy", "no-referrer");
            var bridge = System.IO.File.ReadAllText(Server.MapPath("~/Scripts/itexam-lesson.js"), Encoding.UTF8);
            return Content(InteractiveLessonContent.AddFrameBridge(html, bridge), "text/html", Encoding.UTF8);
        }

        private void IssueFrameToken(InteractiveLessonViewerViewModel viewer, int userId)
        {
            Response.Cache.SetNoStore();
            viewer.FrameToken = InteractiveLessonFrameToken.Current.Issue(userId, viewer.LessonId, viewer.Version, DateTime.UtcNow);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DeleteLesson(int lessonId)
        {
            var result = await _lessonService.DeleteLessonByTeacherAsync(lessonId);
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SetLessonAvailability(int lessonId, bool isPublished, bool isLocked)
        {
            var result = await _lessonService.SetLessonAvailabilityAsync(lessonId, isPublished, isLocked);
            return Json(result);
        }

        /// <summary>
        /// Học sinh lấy danh sách hoặc tìm kiếm ghi chú cá nhân theo từ khóa (toàn bộ bài học hoặc 1 bài cụ thể).
        /// </summary>
        [HttpGet]
        [ValidateInput(false)]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public async Task<JsonResult> GetNotes(int? lessonId = null, string q = null)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _noteService.GetNotesAsync(currentUser, lessonId, q);
            return new JsonResult
            {
                Data = result,
                JsonRequestBehavior = JsonRequestBehavior.AllowGet,
                MaxJsonLength = int.MaxValue
            };
        }

        /// <summary>
        /// Học sinh tạo mới hoặc chỉnh sửa một ghi chú ngắn trong bài học.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveNote(SaveStudentLessonNoteInputModel input)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<StudentLessonNoteItemViewModel>.Fail("Vui lòng nhập đầy đủ tiêu đề và nội dung ghi chú."));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _noteService.SaveNoteAsync(input, currentUser);
            return Json(result);
        }

        /// <summary>
        /// Học sinh xóa một ghi chú cá nhân của mình.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DeleteNote(int id)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _noteService.DeleteNoteAsync(id, currentUser);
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

    internal sealed class LessonUpsertModelBinder : DefaultModelBinder
    {
        protected override object GetPropertyValue(ControllerContext controllerContext, ModelBindingContext bindingContext,
            PropertyDescriptor propertyDescriptor, IModelBinder propertyBinder)
        {
            if (propertyDescriptor.Name == nameof(LessonUpsertViewModel.QuizPassScore))
            {
                var value = bindingContext.ValueProvider.GetValue(bindingContext.ModelName);
                if (value != null && decimal.TryParse(value.AttemptedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
                {
                    bindingContext.ModelState.SetModelValue(bindingContext.ModelName, value);
                    return score;
                }
            }

            return base.GetPropertyValue(controllerContext, bindingContext, propertyDescriptor, propertyBinder);
        }
    }
}